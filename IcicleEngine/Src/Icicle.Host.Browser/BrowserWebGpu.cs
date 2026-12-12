using System.Buffers;
using System.Runtime.CompilerServices;
using Icicle.Gpu;

namespace Icicle.Host.Browser;

/// <summary>Browser <c>navigator.gpu</c> implementation of <see cref="IGpu"/> backed by <see cref="IBrowserBridge"/>.</summary>
public sealed class BrowserWebGpu : IGpu
{
    private const string PipelineErrorPrefix = "ICICLE_PIPELINE_ERROR:";
    private const string AbortErrorPrefix = "ICICLE_GPU_ABORT:";

    private readonly IBrowserBridge _bridge;

    public BrowserWebGpu(IBrowserBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
    }

    public bool IsAvailable => _bridge.GpuHasNavigator();

    public async Task<IGpuAdapter?> RequestAdapterAsync(GpuRequestAdapterOptions? options = null)
    {
        var pref = options?.PowerPreference switch
        {
            GpuPowerPreference.LowPower => "low-power",
            GpuPowerPreference.HighPerformance => "high-performance",
            _ => string.Empty,
        };
        var json = await _bridge.GpuRequestAdapterAsync(options?.ForceFallbackAdapter ?? false, pref).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json)) return null;
        var (handle, info, features, limits) = BrowserGpuJson.ParseAdapter(json);
        return handle == 0 ? null : new BrowserGpuAdapter(_bridge, handle, info, features, limits);
    }

    public GpuTextureFormat GetPreferredCanvasFormat()
    {
        var parsed = GpuEnumExtensions.ParseTextureFormat(_bridge.GpuGetPreferredCanvasFormat());
        return parsed == GpuTextureFormat.Undefined ? GpuTextureFormat.Bgra8Unorm : parsed;
    }

    /// <summary>Attaches a DOM canvas by id or CSS selector and returns an <see cref="IPresentationTarget"/>.</summary>
    public BrowserPresentationTarget AttachCanvas(string windowId, string selectorOrId, bool syncDevicePixelRatio = true)
    {
        var metrics = _bridge.CanvasAttach(windowId, selectorOrId, syncDevicePixelRatio);
        return new BrowserPresentationTarget(_bridge, windowId, metrics, GetPreferredCanvasFormat());
    }

    public void Dispose() { }

    internal static Exception TranslatePipelineError(Exception ex)
    {
        var idx = ex.Message.IndexOf(PipelineErrorPrefix, StringComparison.Ordinal);
        if (idx < 0) return ex;
        var rest = ex.Message[(idx + PipelineErrorPrefix.Length)..];
        var sep = rest.IndexOf(':');
        if (sep < 0) return new GpuPipelineException(rest);
        return new GpuPipelineException(rest[(sep + 1)..], rest[..sep]);
    }

    internal static Exception TranslateAbortError(Exception ex)
    {
        var idx = ex.Message.IndexOf(AbortErrorPrefix, StringComparison.Ordinal);
        if (idx < 0) return ex;
        return new GpuAbortException(ex.Message[(idx + AbortErrorPrefix.Length)..]);
    }

    internal static int[] ToIntArray(ReadOnlySpan<uint> values)
    {
        if (values.IsEmpty) return [];
        var arr = new int[values.Length];
        for (var i = 0; i < values.Length; i++) arr[i] = unchecked((int)values[i]);
        return arr;
    }
}

internal abstract class BrowserGpuObject(IBrowserBridge bridge, int handle, string label) : IDisposable
{
    protected readonly IBrowserBridge Bridge = bridge;
    private int _handle = handle;
    private string _label = label;

    internal int Handle => _handle;

    public string Label
    {
        get => _label;
        set
        {
            _label = value ?? string.Empty;
            if (_handle != 0) OnLabelChanged(_handle, _label);
        }
    }

    protected virtual void OnLabelChanged(int handle, string label)
    {
        if (handle > 0) Bridge.GpuSetLabel(handle, label);
    }

    protected int RequireHandle()
    {
        var h = _handle;
        ObjectDisposedException.ThrowIf(h == 0, this);
        return h;
    }

    public virtual void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h > 0) BrowserGpuReleases.Of(Bridge).Release(h);
    }
}

/// <summary>Holds JS handle releases while any command stream records, because recorded commands carry bare handles until replay.</summary>
internal sealed class BrowserGpuReleases(IBrowserBridge bridge)
{
    // The JS handle table is per bridge, so the deferral is too.
    private static readonly ConditionalWeakTable<IBrowserBridge, BrowserGpuReleases> PerBridge = new();
    private readonly List<int> _pending = [];
    private int _openStreams;

    internal static BrowserGpuReleases Of(IBrowserBridge bridge) => PerBridge.GetValue(bridge, static b => new BrowserGpuReleases(b));

    internal void OpenStream()
    {
        lock (_pending) _openStreams++;
    }

    internal void CloseStream()
    {
        int[] ready;
        lock (_pending)
        {
            if (--_openStreams > 0 || _pending.Count == 0) return;
            ready = [.. _pending];
            _pending.Clear();
        }
        foreach (var h in ready) bridge.GpuRelease(h);
    }

    internal void Release(int handle)
    {
        lock (_pending)
        {
            if (_openStreams > 0)
            {
                _pending.Add(handle);
                return;
            }
        }
        bridge.GpuRelease(handle);
    }
}

public sealed class BrowserGpuAdapter : IGpuAdapter
{
    private readonly IBrowserBridge _bridge;
    private int _handle;

    internal BrowserGpuAdapter(
        IBrowserBridge bridge,
        int handle,
        GpuAdapterInfo info,
        HashSet<string> features,
        GpuLimits limits)
    {
        _bridge = bridge;
        _handle = handle;
        Info = info;
        Features = features;
        Limits = limits;
    }

    public IReadOnlySet<string> Features { get; }
    public GpuLimits Limits { get; }
    public GpuAdapterInfo Info { get; }

    public async Task<IGpuDevice> RequestDeviceAsync(GpuDeviceDescriptor? descriptor = null)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        var descJson = BrowserGpuJson.WriteDeviceDescriptor(descriptor);
        var json = await _bridge.GpuAdapterRequestDeviceAsync(_handle, descJson).ConfigureAwait(false);
        var (handle, queueHandle, tsPeriod, features, limits, info) = BrowserGpuJson.ParseDevice(json);
        return new BrowserGpuDevice(_bridge, handle, queueHandle, tsPeriod, features, limits, info, descriptor?.Label ?? string.Empty);
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) _bridge.GpuRelease(h);
    }
}

public sealed class BrowserGpuDevice : IGpuDevice
{
    private readonly IBrowserBridge _bridge;
    private readonly BrowserGpuQueue _queue;
    private readonly Task<GpuDeviceLostInfo> _lost;
    private BrowserCommandStream? _reusableStream;
    private int _handle;
    private string _label;

    internal BrowserGpuDevice(
        IBrowserBridge bridge,
        int handle,
        int queueHandle,
        double timestampPeriod,
        HashSet<string> features,
        GpuLimits limits,
        GpuAdapterInfo info,
        string label)
    {
        _bridge = bridge;
        _handle = handle;
        _label = label;
        Features = features;
        Limits = limits;
        AdapterInfo = info;
        _queue = new BrowserGpuQueue(bridge, queueHandle, timestampPeriod, DrainUncapturedErrors);
        _lost = AwaitLostAsync(bridge, handle);
    }

    internal int Handle => _handle;

    public string Label
    {
        get => _label;
        set
        {
            _label = value ?? string.Empty;
            if (_handle != 0) _bridge.GpuSetLabel(_handle, _label);
        }
    }

    public IReadOnlySet<string> Features { get; }
    public GpuLimits Limits { get; }
    public GpuAdapterInfo AdapterInfo { get; }
    public IGpuQueue Queue => _queue;
    public Task<GpuDeviceLostInfo> Lost => _lost;
    public event Action<GpuError>? UncapturedError;

    /// <summary>Drains queued browser <c>uncapturederror</c> events and invokes <see cref="UncapturedError"/>.</summary>
    public void DrainUncapturedErrors()
    {
        var h = _handle;
        if (h == 0) return;
        var handler = UncapturedError;
        var errors = BrowserGpuJson.ParseErrors(_bridge.GpuDeviceDrainErrors(h));
        if (handler is null) return;
        for (var i = 0; i < errors.Count; i++) handler(errors[i]);
    }

    public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = _bridge.GpuDeviceCreateBuffer(RequireHandle(), descriptor.Size, (ulong)descriptor.Usage, descriptor.MappedAtCreation, descriptor.Label);
        return new BrowserGpuBuffer(_bridge, h, descriptor);
    }

    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = _bridge.GpuDeviceCreateTexture(RequireHandle(), BrowserGpuJson.WriteTextureDescriptor(descriptor));
        return new BrowserGpuTexture(_bridge, h, descriptor);
    }

    public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null)
    {
        var h = _bridge.GpuDeviceCreateSampler(RequireHandle(), BrowserGpuJson.WriteSamplerDescriptor(descriptor));
        return new BrowserGpuSampler(_bridge, h, descriptor?.Label ?? string.Empty);
    }

    public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = _bridge.GpuDeviceCreateBindGroupLayout(RequireHandle(), BrowserGpuJson.WriteBindGroupLayoutDescriptor(descriptor));
        return new BrowserGpuBindGroupLayout(_bridge, h, descriptor.Label);
    }

    public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var layouts = new int[descriptor.BindGroupLayouts.Count];
        for (var i = 0; i < layouts.Length; i++)
            layouts[i] = GpuUnwrap.Unwrap<BrowserGpuBindGroupLayout>(descriptor.BindGroupLayouts[i]).Handle;
        var h = _bridge.GpuDeviceCreatePipelineLayout(RequireHandle(), layouts, descriptor.Label);
        return new BrowserGpuPipelineLayout(_bridge, h, descriptor.Label);
    }

    public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var layoutHandle = GpuUnwrap.Unwrap<BrowserGpuBindGroupLayout>(descriptor.Layout).Handle;
        var json = BrowserGpuJson.WriteBindGroupDescriptor(
            descriptor.Label,
            layoutHandle,
            descriptor.Entries,
            static b => GpuUnwrap.Unwrap<BrowserGpuBuffer>(b).Handle,
            static s => GpuUnwrap.Unwrap<BrowserGpuSampler>(s).Handle,
            static v => GpuUnwrap.Unwrap<BrowserGpuTextureView>(v).Handle);
        var h = _bridge.GpuDeviceCreateBindGroup(RequireHandle(), json);
        return new BrowserGpuBindGroup(_bridge, h, descriptor.Label);
    }

    public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = _bridge.GpuDeviceCreateShaderModule(RequireHandle(), descriptor.Code, descriptor.Label);
        return new BrowserGpuShaderModule(_bridge, h, descriptor.Label);
    }

    public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var json = SerializeComputePipeline(descriptor);
        try
        {
            var h = _bridge.GpuDeviceCreateComputePipeline(RequireHandle(), json);
            return new BrowserGpuComputePipeline(_bridge, h, descriptor.Label);
        }
        catch (Exception ex)
        {
            throw BrowserWebGpu.TranslatePipelineError(ex);
        }
    }

    public async Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var json = SerializeComputePipeline(descriptor);
        try
        {
            var h = await _bridge.GpuDeviceCreateComputePipelineAsync(RequireHandle(), json).ConfigureAwait(false);
            return new BrowserGpuComputePipeline(_bridge, h, descriptor.Label);
        }
        catch (Exception ex)
        {
            throw BrowserWebGpu.TranslatePipelineError(ex);
        }
    }

    public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var json = SerializeRenderPipeline(descriptor);
        try
        {
            var h = _bridge.GpuDeviceCreateRenderPipeline(RequireHandle(), json);
            return new BrowserGpuRenderPipeline(_bridge, h, descriptor.Label);
        }
        catch (Exception ex)
        {
            throw BrowserWebGpu.TranslatePipelineError(ex);
        }
    }

    public async Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var json = SerializeRenderPipeline(descriptor);
        try
        {
            var h = await _bridge.GpuDeviceCreateRenderPipelineAsync(RequireHandle(), json).ConfigureAwait(false);
            return new BrowserGpuRenderPipeline(_bridge, h, descriptor.Label);
        }
        catch (Exception ex)
        {
            throw BrowserWebGpu.TranslatePipelineError(ex);
        }
    }

    internal BrowserCommandStream RentCommandStream()
    {
        BrowserGpuReleases.Of(_bridge).OpenStream();
        return Interlocked.Exchange(ref _reusableStream, null) ?? new BrowserCommandStream();
    }

    internal void ReturnCommandStream(BrowserCommandStream stream)
    {
        stream.Reset();
        Interlocked.Exchange(ref _reusableStream, stream);
        BrowserGpuReleases.Of(_bridge).CloseStream();
    }

    public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var h = _bridge.GpuDeviceCreateCommandEncoder(RequireHandle(), label);
        return new BrowserGpuCommandEncoder(_bridge, this, RentCommandStream(), h, label);
    }

    public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = _bridge.GpuDeviceCreateRenderBundleEncoder(RequireHandle(), BrowserGpuJson.WriteRenderBundleEncoderDescriptor(descriptor));
        return new BrowserGpuRenderBundleEncoder(_bridge, this, RentCommandStream(), h, descriptor.Label);
    }

    public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = _bridge.GpuDeviceCreateQuerySet(RequireHandle(), descriptor.Type.ToWebGpuString(), checked((int)descriptor.Count), descriptor.Label);
        return new BrowserGpuQuerySet(_bridge, h, descriptor);
    }

    public void PushErrorScope(GpuErrorFilter filter) =>
        _bridge.GpuDevicePushErrorScope(RequireHandle(), filter.ToWebGpuString());

    public async Task<GpuError?> PopErrorScopeAsync()
    {
        var json = await _bridge.GpuDevicePopErrorScopeAsync(RequireHandle()).ConfigureAwait(false);
        return BrowserGpuJson.ParseError(json);
    }

    public void Destroy()
    {
        var h = _handle;
        if (h != 0) _bridge.GpuDeviceDestroy(h);
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
        {
            _queue.Dispose();
            _bridge.GpuRelease(h);
        }
    }

    private int RequireHandle()
    {
        var h = _handle;
        ObjectDisposedException.ThrowIf(h == 0, this);
        return h;
    }

    private static string SerializeComputePipeline(GpuComputePipelineDescriptor descriptor)
    {
        var layoutHandle = descriptor.Layout is null ? 0 : GpuUnwrap.Unwrap<BrowserGpuPipelineLayout>(descriptor.Layout).Handle;
        var moduleHandle = GpuUnwrap.Unwrap<BrowserGpuShaderModule>(descriptor.Compute.Module).Handle;
        return BrowserGpuJson.WriteComputePipelineDescriptor(descriptor, layoutHandle, moduleHandle);
    }

    private static string SerializeRenderPipeline(GpuRenderPipelineDescriptor descriptor)
    {
        var layoutHandle = descriptor.Layout is null ? 0 : GpuUnwrap.Unwrap<BrowserGpuPipelineLayout>(descriptor.Layout).Handle;
        var vertHandle = GpuUnwrap.Unwrap<BrowserGpuShaderModule>(descriptor.Vertex.Module).Handle;
        var fragHandle = descriptor.Fragment is null ? 0 : GpuUnwrap.Unwrap<BrowserGpuShaderModule>(descriptor.Fragment.Module).Handle;
        return BrowserGpuJson.WriteRenderPipelineDescriptor(descriptor, layoutHandle, vertHandle, fragHandle);
    }

    private static async Task<GpuDeviceLostInfo> AwaitLostAsync(IBrowserBridge bridge, int handle)
    {
        try
        {
            var json = await bridge.GpuDeviceAwaitLostAsync(handle).ConfigureAwait(false);
            return BrowserGpuJson.ParseDeviceLost(json);
        }
        catch (Exception ex)
        {
            return new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, ex.Message);
        }
    }
}

internal sealed class BrowserGpuQueue(
    IBrowserBridge bridge,
    int handle,
    double timestampPeriod,
    Action drainErrors) : IGpuQueue
{
    private int _handle = handle;

    public double TimestampPeriod { get; } = timestampPeriod;

    public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        var handles = new int[commandBuffers.Length];
        for (var i = 0; i < commandBuffers.Length; i++)
            handles[i] = GpuUnwrap.Unwrap<BrowserGpuCommandBuffer>(commandBuffers[i]).Handle;
        bridge.GpuQueueSubmit(_handle, handles);
        drainErrors();
    }

    public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        var bufHandle = GpuUnwrap.Unwrap<BrowserGpuBuffer>(buffer).Handle;
        bridge.GpuQueueWriteBuffer(_handle, bufHandle, bufferOffset, data);
    }

    public void WriteTexture(
        in GpuTexelCopyTextureInfo destination,
        ReadOnlySpan<byte> data,
        in GpuTexelCopyBufferLayout dataLayout,
        GpuExtent3D size)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        var texHandle = GpuUnwrap.Unwrap<BrowserGpuTexture>(destination.Texture).Handle;
        var json = BrowserGpuJson.WriteQueueWriteTexture(texHandle, destination, dataLayout, size);
        bridge.GpuQueueWriteTexture(_handle, json, data);
    }

    public async Task OnSubmittedWorkDoneAsync()
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        await bridge.GpuQueueOnSubmittedWorkDoneAsync(_handle).ConfigureAwait(false);
        drainErrors();
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) bridge.GpuRelease(h);
    }
}

internal sealed class BrowserGpuBuffer : BrowserGpuObject, IGpuBuffer
{
    private sealed class MappedBytes(byte[] bytes) : MemoryManager<byte>
    {
        private byte[]? _bytes = bytes;
        private byte[] Bytes => Volatile.Read(ref _bytes) ?? throw new ObjectDisposedException(nameof(MappedBytes));
        public override Span<byte> GetSpan() => Bytes;
        public override MemoryHandle Pin(int elementIndex = 0) => Bytes.AsMemory(elementIndex).Pin();
        public override void Unpin() { } // The returned array pin owns its handle.
        protected override void Dispose(bool disposing) => Volatile.Write(ref _bytes, null);
    }

    private readonly Lock _mapLock = new();
    private BufferMapping _mapping;
    private MappedBytes? _staged;

    internal BrowserGpuBuffer(IBrowserBridge bridge, int handle, GpuBufferDescriptor descriptor)
        : base(bridge, handle, descriptor.Label)
    {
        Size = descriptor.Size;
        Usage = descriptor.Usage;
        _mapping = new(Size, descriptor.MappedAtCreation);
        if (descriptor.MappedAtCreation)
            _staged = new(new byte[checked((int)Size)]);
    }

    public ulong Size { get; }
    public GpuBufferUsage Usage { get; }
    public GpuBufferMapState MapState { get { lock (_mapLock) return _mapping.State; } }

    public async Task MapAsync(GpuMapMode mode, ulong offset = 0, ulong? size = null)
    {
        long generation;
        int h;
        Task pending;
        lock (_mapLock)
        {
            generation = _mapping.Begin(mode, offset, size);
            h = RequireHandle();
            try
            {
                pending = Bridge.GpuBufferMapAsync(h, (ulong)mode, offset, size.HasValue ? (double)size.Value : -1.0);
            }
            catch (Exception ex)
            {
                _mapping.Cancel(generation);
                throw BrowserWebGpu.TranslateAbortError(ex);
            }
        }
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_mapLock) _mapping.Cancel(generation);
            throw BrowserWebGpu.TranslateAbortError(ex);
        }

        lock (_mapLock)
        {
            _mapping.Complete(generation);
            try
            {
                _staged = new(mode == GpuMapMode.Read
                    ? Bridge.GpuBufferReadMappedRange(h, offset, _mapping.Size)
                    : new byte[checked((int)_mapping.Size)]);
            }
            catch
            {
                _mapping.Reset();
                Bridge.GpuBufferUnmap(h);
                throw;
            }
        }
    }

    public Span<byte> GetMappedRange(ulong offset = 0, ulong? size = null) =>
        GetMappedMemory(offset, size).Span;

    public Memory<byte> GetMappedMemory(ulong offset = 0, ulong? size = null)
    {
        lock (_mapLock)
        {
            var len = _mapping.RangeSize(offset, size);
            return _staged!.Memory.Slice(checked((int)(offset - _mapping.Offset)), checked((int)len));
        }
    }

    private void ClearMapping(bool destroy)
    {
        ((IDisposable?)_staged)?.Dispose();
        _staged = null;
        _mapping.Reset(destroy);
    }

    public void Unmap()
    {
        lock (_mapLock)
        {
            if (_mapping.State == GpuBufferMapState.Unmapped) return;
            var h = RequireHandle();
            if (_mapping.Mode == GpuMapMode.Write && _staged is not null && _mapping.Size != 0)
                Bridge.GpuBufferWriteMappedRange(h, _mapping.Offset, _staged.GetSpan());
            ClearMapping(destroy: false);
            Bridge.GpuBufferUnmap(h);
        }
    }

    public void Destroy()
    {
        lock (_mapLock)
        {
            if (_mapping.Destroyed) return;
            ClearMapping(destroy: true);
            if (Handle != 0) Bridge.GpuBufferDestroy(Handle);
        }
    }

    public override void Dispose()
    {
        lock (_mapLock)
        {
            ClearMapping(destroy: true);
            base.Dispose();
        }
    }
}

internal sealed class BrowserGpuTexture : BrowserGpuObject, IGpuTexture
{
    internal BrowserGpuTexture(IBrowserBridge bridge, int handle, GpuTextureDescriptor desc)
        : base(bridge, handle, desc.Label)
    {
        Width = desc.Size.Width;
        Height = desc.Size.Height;
        DepthOrArrayLayers = desc.Size.DepthOrArrayLayers;
        MipLevelCount = desc.MipLevelCount;
        SampleCount = desc.SampleCount;
        Dimension = desc.Dimension;
        Format = desc.Format;
        Usage = desc.Usage;
    }

    internal BrowserGpuTexture(IBrowserBridge bridge, int handle, uint width, uint height, GpuTextureFormat format, GpuTextureUsage usage)
        : base(bridge, handle, string.Empty)
    {
        Width = width;
        Height = height;
        DepthOrArrayLayers = 1;
        MipLevelCount = 1;
        SampleCount = 1;
        Dimension = GpuTextureDimension.D2;
        Format = format;
        Usage = usage;
    }

    public uint Width { get; }
    public uint Height { get; }
    public uint DepthOrArrayLayers { get; }
    public uint MipLevelCount { get; }
    public uint SampleCount { get; }
    public GpuTextureDimension Dimension { get; }
    public GpuTextureFormat Format { get; }
    public GpuTextureUsage Usage { get; }

    private BrowserGpuTextureView? _defaultView;

    public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null)
    {
        if (IsDefaultViewDescriptor(descriptor))
        {
            var cached = Volatile.Read(ref _defaultView);
            if (cached is not null)
                return cached;
            var hDefault = Bridge.GpuTextureCreateView(RequireHandle(), BrowserGpuJson.WriteTextureViewDescriptor(null));
            var created = new BrowserGpuTextureView(Bridge, hDefault, string.Empty, ownedByParent: true);
            var existing = Interlocked.CompareExchange(ref _defaultView, created, null);
            if (existing is not null)
            {
                created.DisposeOwned();
                return existing;
            }
            return created;
        }
        var h = Bridge.GpuTextureCreateView(RequireHandle(), BrowserGpuJson.WriteTextureViewDescriptor(descriptor));
        return new BrowserGpuTextureView(Bridge, h, descriptor?.Label ?? string.Empty);
    }

    private static bool IsDefaultViewDescriptor(GpuTextureViewDescriptor? d) =>
        d is null || (string.IsNullOrEmpty(d.Label) && d.Format is null && d.Dimension is null
            && d.Aspect == GpuTextureAspect.All && d.BaseMipLevel == 0 && d.MipLevelCount is null
            && d.BaseArrayLayer == 0 && d.ArrayLayerCount is null && d.Usage == GpuTextureUsage.None);

    public void Destroy()
    {
        Interlocked.Exchange(ref _defaultView, null)?.DisposeOwned();
        if (Handle != 0) Bridge.GpuTextureDestroy(Handle);
    }

    public override void Dispose()
    {
        Interlocked.Exchange(ref _defaultView, null)?.DisposeOwned();
        base.Dispose();
    }
}

internal sealed class BrowserGpuTextureView(IBrowserBridge bridge, int handle, string label, bool ownedByParent = false)
    : BrowserGpuObject(bridge, handle, label), IGpuTextureView
{
    public override void Dispose()
    {
        if (!ownedByParent) base.Dispose();
    }

    internal void DisposeOwned() => base.Dispose();
}

internal sealed class BrowserGpuSampler(IBrowserBridge bridge, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuSampler;

internal sealed class BrowserGpuBindGroupLayout(IBrowserBridge bridge, int handle, string label, bool ownedByParent = false)
    : BrowserGpuObject(bridge, handle, label), IGpuBindGroupLayout
{
    public override void Dispose()
    {
        if (!ownedByParent) base.Dispose();
    }

    internal void DisposeOwned() => base.Dispose();
}

internal struct BrowserBindGroupLayoutCache
{
    private BrowserGpuBindGroupLayout?[]? _items;

    public BrowserGpuBindGroupLayout GetOrAdd(IBrowserBridge bridge, int pipelineHandle, uint index)
    {
        if (index >= 64)
            return new BrowserGpuBindGroupLayout(bridge, bridge.GpuPipelineGetBindGroupLayout(pipelineHandle, unchecked((int)index)), string.Empty);
        if (_items is not null && index < (uint)_items.Length && _items[index] is { } hit)
            return hit;
        var bgl = new BrowserGpuBindGroupLayout(bridge, bridge.GpuPipelineGetBindGroupLayout(pipelineHandle, unchecked((int)index)), string.Empty, ownedByParent: true);
        var need = (int)index + 1;
        if (_items is null || _items.Length < need)
        {
            var next = new BrowserGpuBindGroupLayout?[Math.Max(4, need)];
            _items?.CopyTo(next, 0);
            _items = next;
        }
        _items[index] = bgl;
        return bgl;
    }

    public void DisposeAll()
    {
        var items = Interlocked.Exchange(ref _items, null);
        if (items is null) return;
        for (var i = 0; i < items.Length; i++)
            Interlocked.Exchange(ref items[i], null)?.DisposeOwned();
    }
}

internal sealed class BrowserGpuPipelineLayout(IBrowserBridge bridge, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuPipelineLayout;

internal sealed class BrowserGpuBindGroup(IBrowserBridge bridge, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuBindGroup;

internal sealed class BrowserGpuShaderModule(IBrowserBridge bridge, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuShaderModule
{
    public async Task<GpuCompilationInfo> GetCompilationInfoAsync()
    {
        var json = await Bridge.GpuShaderGetCompilationInfoAsync(RequireHandle()).ConfigureAwait(false);
        return BrowserGpuJson.ParseCompilationInfo(json);
    }
}

internal sealed class BrowserGpuComputePipeline(IBrowserBridge bridge, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuComputePipeline
{
    private BrowserBindGroupLayoutCache _bgls;

    public IGpuBindGroupLayout GetBindGroupLayout(uint index) =>
        _bgls.GetOrAdd(Bridge, RequireHandle(), index);

    public override void Dispose()
    {
        _bgls.DisposeAll();
        base.Dispose();
    }
}

internal sealed class BrowserGpuRenderPipeline(IBrowserBridge bridge, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuRenderPipeline
{
    private BrowserBindGroupLayoutCache _bgls;

    public IGpuBindGroupLayout GetBindGroupLayout(uint index) =>
        _bgls.GetOrAdd(Bridge, RequireHandle(), index);

    public override void Dispose()
    {
        _bgls.DisposeAll();
        base.Dispose();
    }
}

internal sealed class BrowserGpuCommandBuffer(IBrowserBridge bridge, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuCommandBuffer;

internal sealed class BrowserGpuRenderBundle(IBrowserBridge bridge, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuRenderBundle;

internal sealed class BrowserGpuQuerySet(IBrowserBridge bridge, int handle, GpuQuerySetDescriptor desc)
    : BrowserGpuObject(bridge, handle, desc.Label), IGpuQuerySet
{
    public GpuQueryType Type { get; } = desc.Type;
    public uint Count { get; } = desc.Count;

    public void Destroy()
    {
        if (Handle != 0) Bridge.GpuQuerySetDestroy(Handle);
    }
}

internal sealed class BrowserGpuCommandEncoder(
    IBrowserBridge bridge,
    BrowserGpuDevice device,
    BrowserCommandStream stream,
    int handle,
    string label)
    : BrowserGpuObject(bridge, handle, label), IGpuCommandEncoder
{
    private BrowserCommandStream? _stream = stream;

    private BrowserCommandStream RequireStream()
    {
        var s = _stream;
        ObjectDisposedException.ThrowIf(s is null, this);
        return s;
    }

    public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = RequireHandle();
        var s = RequireStream();
        var slot = s.WriteBeginRenderPass(
            h,
            descriptor,
            static v => GpuUnwrap.Unwrap<BrowserGpuTextureView>(v).Handle,
            static q => GpuUnwrap.Unwrap<BrowserGpuQuerySet>(q).Handle);
        return new BrowserGpuRenderPassEncoder(Bridge, s, slot, descriptor.Label);
    }

    public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null)
    {
        var h = RequireHandle();
        var s = RequireStream();
        var slot = s.WriteBeginComputePass(h, descriptor, static q => GpuUnwrap.Unwrap<BrowserGpuQuerySet>(q).Handle);
        return new BrowserGpuComputePassEncoder(Bridge, s, slot, descriptor?.Label ?? string.Empty);
    }

    public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size) =>
        RequireStream().WriteCopyBufferToBuffer(
            RequireHandle(),
            GpuUnwrap.Unwrap<BrowserGpuBuffer>(source).Handle,
            sourceOffset,
            GpuUnwrap.Unwrap<BrowserGpuBuffer>(destination).Handle,
            destinationOffset,
            size);

    public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) =>
        RequireStream().WriteCopyBufferToTexture(
            RequireHandle(),
            BrowserGpuJson.WriteCopyBufferToTexture(
                GpuUnwrap.Unwrap<BrowserGpuBuffer>(source.Buffer).Handle, source,
                GpuUnwrap.Unwrap<BrowserGpuTexture>(destination.Texture).Handle, destination,
                copySize));

    public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize) =>
        RequireStream().WriteCopyTextureToBuffer(
            RequireHandle(),
            BrowserGpuJson.WriteCopyTextureToBuffer(
                GpuUnwrap.Unwrap<BrowserGpuTexture>(source.Texture).Handle, source,
                GpuUnwrap.Unwrap<BrowserGpuBuffer>(destination.Buffer).Handle, destination,
                copySize));

    public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) =>
        RequireStream().WriteCopyTextureToTexture(
            RequireHandle(),
            BrowserGpuJson.WriteCopyTextureToTexture(
                GpuUnwrap.Unwrap<BrowserGpuTexture>(source.Texture).Handle, source,
                GpuUnwrap.Unwrap<BrowserGpuTexture>(destination.Texture).Handle, destination,
                copySize));

    public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
        RequireStream().WriteClearBuffer(
            RequireHandle(),
            GpuUnwrap.Unwrap<BrowserGpuBuffer>(buffer).Handle,
            offset,
            size.HasValue ? (double)size.Value : -1.0);

    public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) =>
        RequireStream().WriteResolveQuerySet(
            RequireHandle(),
            GpuUnwrap.Unwrap<BrowserGpuQuerySet>(querySet).Handle,
            firstQuery,
            queryCount,
            GpuUnwrap.Unwrap<BrowserGpuBuffer>(destination).Handle,
            destinationOffset);

    public void PushDebugGroup(string groupLabel) => RequireStream().WritePushDebugGroup(RequireHandle(), groupLabel);
    public void PopDebugGroup() => RequireStream().WritePopDebugGroup(RequireHandle());
    public void InsertDebugMarker(string markerLabel) => RequireStream().WriteInsertDebugMarker(RequireHandle(), markerLabel);

    public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null)
    {
        var h = RequireHandle();
        var s = Interlocked.Exchange(ref _stream, null);
        if (s is not null)
        {
            try
            {
                if (!s.IsEmpty)
                    Bridge.GpuReplayCommands(s.WrittenSpan);
            }
            finally
            {
                device.ReturnCommandStream(s);
            }
        }
        var label = descriptor?.Label ?? string.Empty;
        return new BrowserGpuCommandBuffer(Bridge, Bridge.GpuEncoderFinish(h, label), label);
    }

    public override void Dispose()
    {
        var s = Interlocked.Exchange(ref _stream, null);
        if (s is not null) device.ReturnCommandStream(s);
        base.Dispose();
    }
}

internal sealed class BrowserGpuRenderPassEncoder(IBrowserBridge bridge, BrowserCommandStream stream, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuRenderPassEncoder
{
    protected override void OnLabelChanged(int handle, string label) => stream.WriteSetLabel(handle, label);

    public void SetPipeline(IGpuRenderPipeline pipeline) =>
        stream.WriteSetPipeline(RequireHandle(), GpuUnwrap.Unwrap<BrowserGpuRenderPipeline>(pipeline).Handle);

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) =>
        stream.WriteSetBindGroup(RequireHandle(), index, GpuUnwrap.Unwrap<BrowserGpuBindGroup>(bindGroup).Handle, dynamicOffsets);

    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
        stream.WriteSetVertexBuffer(RequireHandle(), slot, GpuUnwrap.Unwrap<BrowserGpuBuffer>(buffer).Handle, offset, size.HasValue ? (double)size.Value : -1.0);

    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null) =>
        stream.WriteSetIndexBuffer(RequireHandle(), GpuUnwrap.Unwrap<BrowserGpuBuffer>(buffer).Handle, indexFormat, offset, size.HasValue ? (double)size.Value : -1.0);

    public void SetViewport(float x, float y, float width, float height, float minDepth, float maxDepth) =>
        stream.WriteSetViewport(RequireHandle(), x, y, width, height, minDepth, maxDepth);

    public void SetScissorRect(uint x, uint y, uint width, uint height) =>
        stream.WriteSetScissorRect(RequireHandle(), x, y, width, height);

    public void SetBlendConstant(GpuColor color) =>
        stream.WriteSetBlendConstant(RequireHandle(), color.R, color.G, color.B, color.A);

    public void SetStencilReference(uint reference) =>
        stream.WriteSetStencilReference(RequireHandle(), reference);

    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0) =>
        stream.WriteDraw(RequireHandle(), vertexCount, instanceCount, firstVertex, firstInstance);

    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0) =>
        stream.WriteDrawIndexed(RequireHandle(), indexCount, instanceCount, firstIndex, baseVertex, firstInstance);

    public void DrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) =>
        stream.WriteDrawIndirect(RequireHandle(), GpuUnwrap.Unwrap<BrowserGpuBuffer>(indirectBuffer).Handle, indirectOffset);

    public void DrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) =>
        stream.WriteDrawIndexedIndirect(RequireHandle(), GpuUnwrap.Unwrap<BrowserGpuBuffer>(indirectBuffer).Handle, indirectOffset);

    public void MultiDrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0) =>
        stream.WriteMultiDrawIndirect(
            RequireHandle(),
            GpuUnwrap.Unwrap<BrowserGpuBuffer>(indirectBuffer).Handle,
            indirectOffset,
            maxDrawCount,
            drawCountBuffer is null ? 0 : GpuUnwrap.Unwrap<BrowserGpuBuffer>(drawCountBuffer).Handle,
            drawCountBufferOffset);

    public void MultiDrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0) =>
        stream.WriteMultiDrawIndexedIndirect(
            RequireHandle(),
            GpuUnwrap.Unwrap<BrowserGpuBuffer>(indirectBuffer).Handle,
            indirectOffset,
            maxDrawCount,
            drawCountBuffer is null ? 0 : GpuUnwrap.Unwrap<BrowserGpuBuffer>(drawCountBuffer).Handle,
            drawCountBufferOffset);

    public void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> bundles)
    {
        Span<int> ids = bundles.Length <= 64 ? stackalloc int[bundles.Length] : new int[bundles.Length];
        for (var i = 0; i < bundles.Length; i++)
            ids[i] = GpuUnwrap.Unwrap<BrowserGpuRenderBundle>(bundles[i]).Handle;
        stream.WriteExecuteBundles(RequireHandle(), ids);
    }

    public void BeginOcclusionQuery(uint queryIndex) => stream.WriteBeginOcclusionQuery(RequireHandle(), queryIndex);
    public void EndOcclusionQuery() => stream.WriteEndOcclusionQuery(RequireHandle());
    public void End() => stream.WriteEndPass(RequireHandle());
}

internal sealed class BrowserGpuComputePassEncoder(IBrowserBridge bridge, BrowserCommandStream stream, int handle, string label)
    : BrowserGpuObject(bridge, handle, label), IGpuComputePassEncoder
{
    protected override void OnLabelChanged(int handle, string label) => stream.WriteSetLabel(handle, label);

    public void SetPipeline(IGpuComputePipeline pipeline) =>
        stream.WriteSetPipeline(RequireHandle(), GpuUnwrap.Unwrap<BrowserGpuComputePipeline>(pipeline).Handle);

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) =>
        stream.WriteSetBindGroup(RequireHandle(), index, GpuUnwrap.Unwrap<BrowserGpuBindGroup>(bindGroup).Handle, dynamicOffsets);

    public void DispatchWorkgroups(uint workgroupCountX, uint workgroupCountY = 1, uint workgroupCountZ = 1) =>
        stream.WriteDispatchWorkgroups(RequireHandle(), workgroupCountX, workgroupCountY, workgroupCountZ);

    public void DispatchWorkgroupsIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) =>
        stream.WriteDispatchWorkgroupsIndirect(RequireHandle(), GpuUnwrap.Unwrap<BrowserGpuBuffer>(indirectBuffer).Handle, indirectOffset);

    public void End() => stream.WriteEndPass(RequireHandle());
}

internal sealed class BrowserGpuRenderBundleEncoder(
    IBrowserBridge bridge,
    BrowserGpuDevice device,
    BrowserCommandStream stream,
    int handle,
    string label)
    : BrowserGpuObject(bridge, handle, label), IGpuRenderBundleEncoder
{
    private BrowserCommandStream? _stream = stream;

    private BrowserCommandStream RequireStream()
    {
        var s = _stream;
        ObjectDisposedException.ThrowIf(s is null, this);
        return s;
    }

    public void SetPipeline(IGpuRenderPipeline pipeline) =>
        RequireStream().WriteSetPipeline(RequireHandle(), GpuUnwrap.Unwrap<BrowserGpuRenderPipeline>(pipeline).Handle);

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) =>
        RequireStream().WriteSetBindGroup(RequireHandle(), index, GpuUnwrap.Unwrap<BrowserGpuBindGroup>(bindGroup).Handle, dynamicOffsets);

    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
        RequireStream().WriteSetVertexBuffer(RequireHandle(), slot, GpuUnwrap.Unwrap<BrowserGpuBuffer>(buffer).Handle, offset, size.HasValue ? (double)size.Value : -1.0);

    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null) =>
        RequireStream().WriteSetIndexBuffer(RequireHandle(), GpuUnwrap.Unwrap<BrowserGpuBuffer>(buffer).Handle, indexFormat, offset, size.HasValue ? (double)size.Value : -1.0);

    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0) =>
        RequireStream().WriteDraw(RequireHandle(), vertexCount, instanceCount, firstVertex, firstInstance);

    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0) =>
        RequireStream().WriteDrawIndexed(RequireHandle(), indexCount, instanceCount, firstIndex, baseVertex, firstInstance);

    public IGpuRenderBundle Finish(GpuRenderBundleDescriptor? descriptor = null)
    {
        var h = RequireHandle();
        var s = Interlocked.Exchange(ref _stream, null);
        if (s is not null)
        {
            try
            {
                if (!s.IsEmpty)
                    Bridge.GpuReplayCommands(s.WrittenSpan);
            }
            finally
            {
                device.ReturnCommandStream(s);
            }
        }
        var label = descriptor?.Label ?? string.Empty;
        return new BrowserGpuRenderBundle(Bridge, Bridge.GpuRbeFinish(h, label), label);
    }

    public override void Dispose()
    {
        var s = Interlocked.Exchange(ref _stream, null);
        if (s is not null) device.ReturnCommandStream(s);
        base.Dispose();
    }
}

public sealed class BrowserGpuCanvasContext : IGpuCanvasContext
{
    private readonly IBrowserBridge _bridge;
    private readonly bool _ownsHandle;
    private int _handle;
    private GpuCanvasConfiguration? _configuration;
    private BrowserGpuTexture? _current;

    public BrowserGpuCanvasContext(IBrowserBridge bridge, int contextHandle, bool ownsHandle = true)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _handle = contextHandle;
        _ownsHandle = ownsHandle;
    }

    public void Configure(GpuCanvasConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        var devHandle = GpuUnwrap.Unwrap<BrowserGpuDevice>(configuration.Device).Handle;
        ReleaseCurrentTexture();
        _bridge.GpuCanvasConfigure(_handle, BrowserGpuJson.WriteCanvasConfiguration(devHandle, configuration));
        _configuration = configuration;
    }

    public void Unconfigure()
    {
        ReleaseCurrentTexture();
        if (_handle != 0) _bridge.GpuCanvasUnconfigure(_handle);
        _configuration = null;
    }

    public GpuCanvasConfiguration? GetConfiguration() => _configuration;

    /// <summary>Acquires from the browser on every call (a main-thread canvas texture expires with its frame) and releases the previous texture and its views; <see cref="Present"/> releases it too.</summary>
    public IGpuTexture GetCurrentTexture()
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        ReleaseCurrentTexture();
        var (texHandle, w, h, fmt, usage) = BrowserGpuJson.ParseCanvasTexture(_bridge.GpuCanvasGetCurrentTexture(_handle));
        return _current = new BrowserGpuTexture(_bridge, texHandle, w, h, fmt, usage);
    }

    /// <summary>Main-thread canvases swap automatically; <c>OffscreenCanvas</c> workers copy and submit to the live swapchain texture in one JS turn.</summary>
    public void Present()
    {
        if (_handle != 0) _bridge.GpuCanvasPresent(_handle);
        ReleaseCurrentTexture();
    }

    private void ReleaseCurrentTexture() => Interlocked.Exchange(ref _current, null)?.Dispose();

    public void Dispose()
    {
        ReleaseCurrentTexture();
        var h = Interlocked.Exchange(ref _handle, 0);
        _configuration = null;
        if (h != 0 && _ownsHandle) _bridge.GpuRelease(h);
    }
}

/// <summary>Canvas-backed <see cref="IPresentationTarget"/> tracking pixel size and <c>scaleFactor = canvas.width / shownWidth</c>.</summary>
public sealed class BrowserPresentationTarget : IPresentationTarget, IDisposable
{
    private readonly IBrowserBridge _bridge;
    private BrowserGpuCanvasContext? _context;
    private BrowserCanvasMetrics _metrics;
    private bool _disposed;

    internal BrowserPresentationTarget(
        IBrowserBridge bridge,
        string windowId,
        BrowserCanvasMetrics metrics,
        GpuTextureFormat format)
    {
        _bridge = bridge;
        WindowId = windowId;
        _metrics = metrics;
        Format = format;
        if (metrics.ContextHandle != 0)
            _context = new BrowserGpuCanvasContext(bridge, metrics.ContextHandle, ownsHandle: false);
        _bridge.CanvasSetResizeCallback(windowId, UpdateCachedMetrics);
    }

    public string WindowId { get; }
    public IGpuCanvasContext? CanvasContext => _context;
    public uint Width => _metrics.Width;
    public uint Height => _metrics.Height;
    public float ScaleFactor => _metrics.ScaleFactor;
    public GpuTextureFormat Format { get; }

    /// <summary>Called after the canvas resizes or its device pixel ratio changes.</summary>
    internal Action? Resized { get; set; }

    private void UpdateCachedMetrics(BrowserCanvasMetrics metrics)
    {
        if (_disposed) return;
        _metrics = metrics;
        Resized?.Invoke();
    }

    public static float ComputeScaleFactor(uint canvasWidth, double shownWidth, double devicePixelRatio = 1.0)
    {
        if (shownWidth > 0.0 && canvasWidth > 0)
            return (float)(canvasWidth / shownWidth);
        return devicePixelRatio > 0.0 ? (float)devicePixelRatio : 1f;
    }

    public BrowserCanvasMetrics RefreshMetrics()
    {
        if (!_disposed)
            _metrics = _bridge.CanvasGetMetrics(WindowId);
        return _metrics;
    }

    public void SetPixelSize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _bridge.CanvasSetSize(WindowId, checked((int)width), checked((int)height));
        _metrics = _metrics with
        {
            Width = width,
            Height = height,
            ScaleFactor = ComputeScaleFactor(width, _metrics.ShownWidth, _metrics.DevicePixelRatio),
        };
    }

    public void Configure(IGpuDevice device, GpuTextureUsage usage = GpuTextureUsage.RenderAttachment)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_context is null)
            throw new GpuException($"Window \"{WindowId}\" has no WebGPU canvas context.");
        RefreshMetrics();
        _context.Configure(new GpuCanvasConfiguration
        {
            Device = device,
            Format = Format,
            Usage = usage,
            Width = _metrics.Width,
            Height = _metrics.Height,
        });
    }

    public void Unconfigure() => _context?.Unconfigure();

    public IGpuTexture GetCurrentTexture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_context is null)
            throw new GpuException($"Window \"{WindowId}\" has no WebGPU canvas context.");
        var tex = _context.GetCurrentTexture();
        if (tex.Width != _metrics.Width || tex.Height != _metrics.Height)
        {
            _metrics = _metrics with
            {
                Width = tex.Width,
                Height = tex.Height,
                ScaleFactor = ComputeScaleFactor(tex.Width, _metrics.ShownWidth, _metrics.DevicePixelRatio),
            };
        }
        return tex;
    }

    public void Present() => _context?.Present();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bridge.CanvasSetResizeCallback(WindowId, null);
        _context?.Dispose();
        _context = null;
        _bridge.CanvasDetach(WindowId);
    }
}
