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

internal abstract class BrowserGpuObject(BrowserGpuDevice device, int handle, string label) : GpuObject(device, handle, label)
{
    protected new BrowserGpuDevice Device => (BrowserGpuDevice)base.Device;
    protected IBrowserBridge Bridge => Device.Bridge;

    /// <summary>How the script side spells an omitted size.</summary>
    internal static double SizeOrRest(ulong? size) => size ?? -1.0;

    protected override void Relabel(nint handle, string label) => Bridge.GpuSetLabel((int)handle, label);
    protected override void Release(nint handle) => BrowserGpuReleases.Of(Bridge).Release((int)handle);
}

/// <summary>A pass lives only in the command stream: its handle names a slot there, and there is nothing to release.</summary>
internal abstract class BrowserGpuPass(BrowserGpuDevice device, BrowserGpuEncoder? encoder, int slot, string label)
    : GpuObject(device, slot, label)
{
    // A pass without an encoder has no slot either, and so writes nothing. The stream is the encoder's only until it
    // finishes, so every write asks for it.
    protected BrowserCommandStream Stream => encoder!.Stream;

    protected static double SizeOrRest(ulong? size) => BrowserGpuObject.SizeOrRest(size);

    protected override void Relabel(nint handle, string label) => Stream.WriteSetLabel((int)handle, label);
    protected override void Release(nint handle) { }

    public void End()
    {
        if (Use(out var pass)) Stream.WriteEndPass((int)pass);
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
    private readonly TaskCompletionSource<GpuDeviceLostInfo> _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        _queue = new BrowserGpuQueue(this, queueHandle, timestampPeriod);
        _ = AwaitLostAsync(handle);
    }

    internal int Handle => _handle;
    /// <summary>0 once the device is lost, destroyed or disposed.</summary>
    private int LiveHandle => Lost.IsCompleted ? 0 : _handle;
    internal IBrowserBridge Bridge => _bridge;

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
    public Task<GpuDeviceLostInfo> Lost => _lost.Task;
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
        var h = LiveHandle is var dev and not 0 ? _bridge.GpuDeviceCreateBuffer(dev, descriptor.Size, (ulong)descriptor.Usage, descriptor.MappedAtCreation, descriptor.Label) : 0;
        return new BrowserGpuBuffer(this, h, descriptor);
    }

    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = LiveHandle is var dev and not 0 ? _bridge.GpuDeviceCreateTexture(dev, BrowserGpuJson.WriteTextureDescriptor(descriptor)) : 0;
        return new BrowserGpuTexture(this, h, descriptor);
    }

    public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null)
    {
        var h = LiveHandle is var dev and not 0 ? _bridge.GpuDeviceCreateSampler(dev, BrowserGpuJson.WriteSamplerDescriptor(descriptor)) : 0;
        return new BrowserGpuSampler(this, h, descriptor?.Label ?? string.Empty);
    }

    public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = LiveHandle is var dev and not 0 ? _bridge.GpuDeviceCreateBindGroupLayout(dev, BrowserGpuJson.WriteBindGroupLayoutDescriptor(descriptor)) : 0;
        return new BrowserGpuBindGroupLayout(this, h, descriptor.Label);
    }

    public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var handles = new GpuHandles(LiveHandle);
        var layouts = new int[descriptor.BindGroupLayouts.Count];
        for (var i = 0; i < layouts.Length; i++)
            layouts[i] = (int)handles.Of(descriptor.BindGroupLayouts[i]);
        var h = !handles.Live ? 0 : _bridge.GpuDeviceCreatePipelineLayout(_handle, layouts, descriptor.Label);
        return new BrowserGpuPipelineLayout(this, h, descriptor.Label);
    }

    public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var handles = new GpuHandles(LiveHandle);
        int Of(object used) => (int)handles.Of(used);
        var json = BrowserGpuJson.WriteBindGroupDescriptor(descriptor.Label, Of(descriptor.Layout), descriptor.Entries, Of, Of, Of);
        return new BrowserGpuBindGroup(this, handles.Live ? _bridge.GpuDeviceCreateBindGroup(_handle, json) : 0, descriptor.Label);
    }

    public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (LiveHandle == 0) return new BrowserGpuShaderModule(this, 0, descriptor.Label);
        PushErrorScope(GpuErrorFilter.Validation);
        try
        {
            return new BrowserGpuShaderModule(this, _bridge.GpuDeviceCreateShaderModule(_handle, descriptor.Code, descriptor.Label), descriptor.Label);
        }
        finally
        {
            _ = PopErrorScopeAsync();
        }
    }

    public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var json = SerializeComputePipeline(descriptor, out var live);
        try
        {
            var h = !live ? 0 : _bridge.GpuDeviceCreateComputePipeline(_handle, json);
            return new BrowserGpuComputePipeline(this, h, descriptor.Label);
        }
        catch (Exception ex)
        {
            throw BrowserWebGpu.TranslatePipelineError(ex);
        }
    }

    public async Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var json = SerializeComputePipeline(descriptor, out var live);
        try
        {
            var h = !live ? 0 : await _bridge.GpuDeviceCreateComputePipelineAsync(_handle, json).ConfigureAwait(false);
            return new BrowserGpuComputePipeline(this, h, descriptor.Label);
        }
        catch (Exception ex)
        {
            throw BrowserWebGpu.TranslatePipelineError(ex);
        }
    }

    public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var json = SerializeRenderPipeline(descriptor, out var live);
        try
        {
            var h = !live ? 0 : _bridge.GpuDeviceCreateRenderPipeline(_handle, json);
            return new BrowserGpuRenderPipeline(this, h, descriptor.Label);
        }
        catch (Exception ex)
        {
            throw BrowserWebGpu.TranslatePipelineError(ex);
        }
    }

    public async Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var json = SerializeRenderPipeline(descriptor, out var live);
        try
        {
            var h = !live ? 0 : await _bridge.GpuDeviceCreateRenderPipelineAsync(_handle, json).ConfigureAwait(false);
            return new BrowserGpuRenderPipeline(this, h, descriptor.Label);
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
        var h = LiveHandle is var dev and not 0 ? _bridge.GpuDeviceCreateCommandEncoder(dev, label) : 0;
        return new BrowserGpuCommandEncoder(this, RentCommandStream(), h, label);
    }

    public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = LiveHandle is var dev and not 0 ? _bridge.GpuDeviceCreateRenderBundleEncoder(dev, BrowserGpuJson.WriteRenderBundleEncoderDescriptor(descriptor)) : 0;
        return new BrowserGpuRenderBundleEncoder(this, RentCommandStream(), h, descriptor.Label);
    }

    public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = LiveHandle is var dev and not 0 ? _bridge.GpuDeviceCreateQuerySet(dev, descriptor.Type.ToWebGpuString(), checked((int)descriptor.Count), descriptor.Label) : 0;
        return new BrowserGpuQuerySet(this, h, descriptor);
    }

    public void PushErrorScope(GpuErrorFilter filter)
    {
        if (LiveHandle is var dev and not 0) _bridge.GpuDevicePushErrorScope(dev, filter.ToWebGpuString());
    }

    public async Task<GpuError?> PopErrorScopeAsync() =>
        LiveHandle is var dev and not 0 ? BrowserGpuJson.ParseError(await _bridge.GpuDevicePopErrorScopeAsync(dev).ConfigureAwait(false)) : null;

    public void Destroy()
    {
        if (_handle == 0) return;
        _bridge.GpuDeviceDestroy(_handle);
        _lost.TrySetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Destroyed, "Device was destroyed"));
    }

    public void Dispose()
    {
        Destroy();
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h == 0) return;
        _queue.Dispose();
        _bridge.GpuRelease(h);
    }

    private string SerializeComputePipeline(GpuComputePipelineDescriptor descriptor, out bool live)
    {
        var handles = new GpuHandles(LiveHandle);
        var layout = (int)handles.OfOptional(descriptor.Layout);
        var module = (int)handles.Of(descriptor.Compute.Module);
        live = handles.Live;
        return BrowserGpuJson.WriteComputePipelineDescriptor(descriptor, layout, module);
    }

    private string SerializeRenderPipeline(GpuRenderPipelineDescriptor descriptor, out bool live)
    {
        var handles = new GpuHandles(LiveHandle);
        var layout = (int)handles.OfOptional(descriptor.Layout);
        var vertex = (int)handles.Of(descriptor.Vertex.Module);
        var fragment = (int)handles.OfOptional(descriptor.Fragment?.Module);
        live = handles.Live;
        return BrowserGpuJson.WriteRenderPipelineDescriptor(descriptor, layout, vertex, fragment);
    }

    private async Task AwaitLostAsync(int handle)
    {
        try
        {
            _lost.TrySetResult(BrowserGpuJson.ParseDeviceLost(await _bridge.GpuDeviceAwaitLostAsync(handle).ConfigureAwait(false)));
        }
        catch (Exception ex)
        {
            _lost.TrySetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, ex.Message));
        }
    }
}

internal sealed class BrowserGpuQueue(BrowserGpuDevice device, int handle, double timestampPeriod)
    : BrowserGpuObject(device, handle, string.Empty), IGpuQueue
{
    public double TimestampPeriod { get; } = timestampPeriod;

    public void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers)
    {
        var h = Use();
        var handles = new List<int>(commandBuffers.Length);
        foreach (var commands in commandBuffers)
        {
            if (HandleOf(commands) is var handle and not 0) handles.Add((int)handle);
        }
        if (h == 0 || (handles.Count == 0 && !commandBuffers.IsEmpty)) return;
        Bridge.GpuQueueSubmit((int)h, [.. handles]);
        Device.DrainUncapturedErrors();
    }

    public void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data)
    {
        if (Use(buffer, out var h, out var buf)) Bridge.GpuQueueWriteBuffer((int)h, (int)buf, bufferOffset, data);
    }

    public void WriteTexture(
        in GpuTexelCopyTextureInfo destination,
        ReadOnlySpan<byte> data,
        in GpuTexelCopyBufferLayout dataLayout,
        GpuExtent3D size)
    {
        if (Use(destination.Texture, out var h, out var tex))
            Bridge.GpuQueueWriteTexture((int)h, BrowserGpuJson.WriteQueueWriteTexture((int)tex, destination, dataLayout, size), data);
    }

    public async Task OnSubmittedWorkDoneAsync()
    {
        if (!Use(out var h)) return;
        await Bridge.GpuQueueOnSubmittedWorkDoneAsync((int)h).ConfigureAwait(false);
        Device.DrainUncapturedErrors();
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

    internal BrowserGpuBuffer(BrowserGpuDevice device, int handle, GpuBufferDescriptor descriptor)
        : base(device, handle, descriptor.Label)
    {
        Size = descriptor.Size;
        Usage = descriptor.Usage;
        _mapping = new(Size, descriptor.MappedAtCreation && handle != 0);
        if (_mapping.State == GpuBufferMapState.Mapped)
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
            if (!Use(out var handle)) throw new GpuAbortException("The device was destroyed.");
            h = (int)handle;
            generation = _mapping.Begin(mode, offset, size);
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
            Use();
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
            Use();
            var h = (int)Handle;
            if (_mapping.State == GpuBufferMapState.Unmapped) return;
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
            if (Handle != 0) Bridge.GpuBufferDestroy((int)Handle);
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

internal sealed class BrowserGpuTexture(BrowserGpuDevice device, int handle, GpuTextureDescriptor desc)
    : GpuTextureBase(device, handle, desc)
{
    private new BrowserGpuDevice Device => (BrowserGpuDevice)base.Device;

    protected override void Relabel(nint handle, string label) => Device.Bridge.GpuSetLabel((int)handle, label);
    protected override void Release(nint handle) => BrowserGpuReleases.Of(Device.Bridge).Release((int)handle);
    protected override void DestroyHandle(nint handle) => Device.Bridge.GpuTextureDestroy((int)handle);

    protected override GpuObject MakeView(nint handle, GpuTextureViewDescriptor? descriptor) => new BrowserGpuTextureView(
        Device,
        handle == 0 ? 0 : Device.Bridge.GpuTextureCreateView((int)handle, BrowserGpuJson.WriteTextureViewDescriptor(descriptor)),
        descriptor?.Label ?? string.Empty);
}

internal sealed class BrowserGpuTextureView(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuObject(device, handle, label), IGpuTextureView;

internal sealed class BrowserGpuSampler(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuObject(device, handle, label), IGpuSampler;

internal sealed class BrowserGpuBindGroupLayout(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuObject(device, handle, label), IGpuBindGroupLayout;

internal sealed class BrowserGpuPipelineLayout(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuObject(device, handle, label), IGpuPipelineLayout;

internal sealed class BrowserGpuBindGroup(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuObject(device, handle, label), IGpuBindGroup;

internal sealed class BrowserGpuShaderModule(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuObject(device, handle, label), IGpuShaderModule
{
    public async Task<GpuCompilationInfo> GetCompilationInfoAsync() => Use(out var h)
        ? BrowserGpuJson.ParseCompilationInfo(await Bridge.GpuShaderGetCompilationInfoAsync((int)h).ConfigureAwait(false))
        : GpuCompilationInfo.Empty;
}

internal abstract class BrowserGpuPipeline(BrowserGpuDevice device, int handle, string label) : GpuPipelineBase(device, handle, label)
{
    private new BrowserGpuDevice Device => (BrowserGpuDevice)base.Device;

    protected override void Relabel(nint handle, string label) => Device.Bridge.GpuSetLabel((int)handle, label);
    protected override void Release(nint handle) => BrowserGpuReleases.Of(Device.Bridge).Release((int)handle);

    protected override GpuObject MakeLayout(nint handle, uint index) => new BrowserGpuBindGroupLayout(
        Device,
        handle == 0 ? 0 : Device.Bridge.GpuPipelineGetBindGroupLayout((int)handle, unchecked((int)index)),
        string.Empty);
}

internal sealed class BrowserGpuComputePipeline(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuPipeline(device, handle, label), IGpuComputePipeline;

internal sealed class BrowserGpuRenderPipeline(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuPipeline(device, handle, label), IGpuRenderPipeline;

internal sealed class BrowserGpuCommandBuffer(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuObject(device, handle, label), IGpuCommandBuffer;

internal sealed class BrowserGpuRenderBundle(BrowserGpuDevice device, int handle, string label)
    : BrowserGpuObject(device, handle, label), IGpuRenderBundle;

internal sealed class BrowserGpuQuerySet(BrowserGpuDevice device, int handle, GpuQuerySetDescriptor desc)
    : BrowserGpuObject(device, handle, desc.Label), IGpuQuerySet
{
    public GpuQueryType Type { get; } = desc.Type;
    public uint Count { get; } = desc.Count;

    public void Destroy()
    {
        if (Handle != 0) Bridge.GpuQuerySetDestroy((int)Handle);
    }
}

/// <summary>An encoder whose commands collect in a stream that <c>Finish</c> replays in one call.</summary>
internal abstract class BrowserGpuEncoder(BrowserGpuDevice device, BrowserCommandStream stream, int handle, string label)
    : BrowserGpuObject(device, handle, label)
{
    private BrowserCommandStream? _stream = stream;

    internal BrowserCommandStream Stream
    {
        get
        {
            var s = _stream;
            ObjectDisposedException.ThrowIf(s is null, this);
            return s;
        }
    }

    /// <summary>Replays the recorded commands and returns the handle to finish; 0 when there is nothing to finish.</summary>
    protected int Replay()
    {
        var h = (int)Use();
        if (Interlocked.Exchange(ref _stream, null) is not { } s) return h;
        try
        {
            if (h != 0 && !s.IsEmpty) Bridge.GpuReplayCommands(s.WrittenSpan);
        }
        finally
        {
            Device.ReturnCommandStream(s);
        }
        return h;
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _stream, null) is { } s) Device.ReturnCommandStream(s);
        base.Dispose();
    }
}

internal sealed class BrowserGpuCommandEncoder(BrowserGpuDevice device, BrowserCommandStream stream, int handle, string label)
    : BrowserGpuEncoder(device, stream, handle, label), IGpuCommandEncoder
{
    // Every object is looked at before the first byte is written, so a refused pass leaves nothing in the stream.
    public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var h = Use();
        var handles = new GpuHandles(h);
        for (var i = 0; i < descriptor.ColorAttachments.Count; i++)
        {
            handles.OfOptional(descriptor.ColorAttachments[i].View);
            handles.OfOptional(descriptor.ColorAttachments[i].ResolveTarget);
        }
        handles.OfOptional(descriptor.DepthStencilAttachment?.View);
        handles.OfOptional(descriptor.OcclusionQuerySet);
        handles.OfOptional(descriptor.TimestampWrites?.QuerySet);
        if (!handles.Live) return new BrowserGpuRenderPassEncoder(Device, null, 0, descriptor.Label);
        var slot = Stream.WriteBeginRenderPass((int)h, descriptor, static v => (int)HandleOf(v), static q => (int)HandleOf(q));
        return new BrowserGpuRenderPassEncoder(Device, this, slot, descriptor.Label);
    }

    public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var h = Use();
        var handles = new GpuHandles(h);
        handles.OfOptional(descriptor?.TimestampWrites?.QuerySet);
        if (!handles.Live) return new BrowserGpuComputePassEncoder(Device, null, 0, label);
        var slot = Stream.WriteBeginComputePass((int)h, descriptor, static q => (int)HandleOf(q));
        return new BrowserGpuComputePassEncoder(Device, this, slot, label);
    }

    public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size)
    {
        if (Use(source, destination, out var h, out var src, out var dst))
            Stream.WriteCopyBufferToBuffer((int)h, (int)src, sourceOffset, (int)dst, destinationOffset, size);
    }

    public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
    {
        if (Use(source.Buffer, destination.Texture, out var h, out var src, out var dst))
            Stream.WriteCopyBufferToTexture((int)h, BrowserGpuJson.WriteCopyBufferToTexture((int)src, source, (int)dst, destination, copySize));
    }

    public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize)
    {
        if (Use(source.Texture, destination.Buffer, out var h, out var src, out var dst))
            Stream.WriteCopyTextureToBuffer((int)h, BrowserGpuJson.WriteCopyTextureToBuffer((int)src, source, (int)dst, destination, copySize));
    }

    public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
    {
        if (Use(source.Texture, destination.Texture, out var h, out var src, out var dst))
            Stream.WriteCopyTextureToTexture((int)h, BrowserGpuJson.WriteCopyTextureToTexture((int)src, source, (int)dst, destination, copySize));
    }

    public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
    {
        if (Use(buffer, out var h, out var buf)) Stream.WriteClearBuffer((int)h, (int)buf, offset, SizeOrRest(size));
    }

    public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset)
    {
        if (Use(querySet, destination, out var h, out var queries, out var dst))
            Stream.WriteResolveQuerySet((int)h, (int)queries, firstQuery, queryCount, (int)dst, destinationOffset);
    }

    public void PushDebugGroup(string groupLabel)
    {
        if (Use(out var h)) Stream.WritePushDebugGroup((int)h, groupLabel);
    }

    public void PopDebugGroup()
    {
        if (Use(out var h)) Stream.WritePopDebugGroup((int)h);
    }

    public void InsertDebugMarker(string markerLabel)
    {
        if (Use(out var h)) Stream.WriteInsertDebugMarker((int)h, markerLabel);
    }

    public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null)
    {
        var h = Replay();
        var label = descriptor?.Label ?? string.Empty;
        return new BrowserGpuCommandBuffer(Device, h == 0 ? 0 : Bridge.GpuEncoderFinish(h, label), label);
    }
}

internal sealed class BrowserGpuRenderPassEncoder(BrowserGpuDevice device, BrowserGpuEncoder? encoder, int slot, string label)
    : BrowserGpuPass(device, encoder, slot, label), IGpuRenderPassEncoder
{
    public void SetPipeline(IGpuRenderPipeline pipeline)
    {
        if (Use(pipeline, out var h, out var pipe)) Stream.WriteSetPipeline((int)h, (int)pipe);
    }

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        if (Use(bindGroup, out var h, out var group)) Stream.WriteSetBindGroup((int)h, index, (int)group, dynamicOffsets);
    }

    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
    {
        if (Use(buffer, out var h, out var buf)) Stream.WriteSetVertexBuffer((int)h, slot, (int)buf, offset, SizeOrRest(size));
    }

    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null)
    {
        if (Use(buffer, out var h, out var buf)) Stream.WriteSetIndexBuffer((int)h, (int)buf, indexFormat, offset, SizeOrRest(size));
    }

    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0)
    {
        if (Use(out var h)) Stream.WriteDraw((int)h, vertexCount, instanceCount, firstVertex, firstInstance);
    }

    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0)
    {
        if (Use(out var h)) Stream.WriteDrawIndexed((int)h, indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
    }

    public void SetViewport(float x, float y, float width, float height, float minDepth, float maxDepth)
    {
        if (Use(out var h)) Stream.WriteSetViewport((int)h, x, y, width, height, minDepth, maxDepth);
    }

    public void SetScissorRect(uint x, uint y, uint width, uint height)
    {
        if (Use(out var h)) Stream.WriteSetScissorRect((int)h, x, y, width, height);
    }

    public void SetBlendConstant(GpuColor color)
    {
        if (Use(out var h)) Stream.WriteSetBlendConstant((int)h, color.R, color.G, color.B, color.A);
    }

    public void SetStencilReference(uint reference)
    {
        if (Use(out var h)) Stream.WriteSetStencilReference((int)h, reference);
    }

    public void DrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
    {
        if (Use(indirectBuffer, out var h, out var buf)) Stream.WriteDrawIndirect((int)h, (int)buf, indirectOffset);
    }

    public void DrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
    {
        if (Use(indirectBuffer, out var h, out var buf)) Stream.WriteDrawIndexedIndirect((int)h, (int)buf, indirectOffset);
    }

    public void MultiDrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0)
    {
        if (UseIndirect(indirectBuffer, drawCountBuffer, out var h, out var buf, out var count))
            Stream.WriteMultiDrawIndirect(h, buf, indirectOffset, maxDrawCount, count, drawCountBufferOffset);
    }

    public void MultiDrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0)
    {
        if (UseIndirect(indirectBuffer, drawCountBuffer, out var h, out var buf, out var count))
            Stream.WriteMultiDrawIndexedIndirect(h, buf, indirectOffset, maxDrawCount, count, drawCountBufferOffset);
    }

    private bool UseIndirect(IGpuBuffer indirect, IGpuBuffer? drawCount, out int pass, out int indirectHandle, out int drawCountHandle)
    {
        pass = (int)Use();
        var handles = new GpuHandles(pass);
        indirectHandle = (int)handles.Of(indirect);
        drawCountHandle = (int)handles.OfOptional(drawCount);
        return handles.Live;
    }

    public void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> bundles)
    {
        var handles = new GpuHandles(Use());
        Span<int> ids = bundles.Length <= 64 ? stackalloc int[bundles.Length] : new int[bundles.Length];
        for (var i = 0; i < bundles.Length; i++)
            ids[i] = (int)handles.Of(bundles[i]);
        if (handles.Live) Stream.WriteExecuteBundles((int)Handle, ids);
    }

    public void BeginOcclusionQuery(uint queryIndex)
    {
        if (Use(out var h)) Stream.WriteBeginOcclusionQuery((int)h, queryIndex);
    }

    public void EndOcclusionQuery()
    {
        if (Use(out var h)) Stream.WriteEndOcclusionQuery((int)h);
    }
}

internal sealed class BrowserGpuComputePassEncoder(BrowserGpuDevice device, BrowserGpuEncoder? encoder, int slot, string label)
    : BrowserGpuPass(device, encoder, slot, label), IGpuComputePassEncoder
{
    public void SetPipeline(IGpuComputePipeline pipeline)
    {
        if (Use(pipeline, out var h, out var pipe)) Stream.WriteSetPipeline((int)h, (int)pipe);
    }

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        if (Use(bindGroup, out var h, out var group)) Stream.WriteSetBindGroup((int)h, index, (int)group, dynamicOffsets);
    }

    public void DispatchWorkgroups(uint workgroupCountX, uint workgroupCountY = 1, uint workgroupCountZ = 1)
    {
        if (Use(out var h)) Stream.WriteDispatchWorkgroups((int)h, workgroupCountX, workgroupCountY, workgroupCountZ);
    }

    public void DispatchWorkgroupsIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
    {
        if (Use(indirectBuffer, out var h, out var buf)) Stream.WriteDispatchWorkgroupsIndirect((int)h, (int)buf, indirectOffset);
    }
}

internal sealed class BrowserGpuRenderBundleEncoder(BrowserGpuDevice device, BrowserCommandStream stream, int handle, string label)
    : BrowserGpuEncoder(device, stream, handle, label), IGpuRenderBundleEncoder
{
    public void SetPipeline(IGpuRenderPipeline pipeline)
    {
        if (Use(pipeline, out var h, out var pipe)) Stream.WriteSetPipeline((int)h, (int)pipe);
    }

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        if (Use(bindGroup, out var h, out var group)) Stream.WriteSetBindGroup((int)h, index, (int)group, dynamicOffsets);
    }

    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
    {
        if (Use(buffer, out var h, out var buf)) Stream.WriteSetVertexBuffer((int)h, slot, (int)buf, offset, SizeOrRest(size));
    }

    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null)
    {
        if (Use(buffer, out var h, out var buf)) Stream.WriteSetIndexBuffer((int)h, (int)buf, indexFormat, offset, SizeOrRest(size));
    }

    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0)
    {
        if (Use(out var h)) Stream.WriteDraw((int)h, vertexCount, instanceCount, firstVertex, firstInstance);
    }

    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0)
    {
        if (Use(out var h)) Stream.WriteDrawIndexed((int)h, indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
    }

    public IGpuRenderBundle Finish(GpuRenderBundleDescriptor? descriptor = null)
    {
        var h = Replay();
        var label = descriptor?.Label ?? string.Empty;
        return new BrowserGpuRenderBundle(Device, h == 0 ? 0 : Bridge.GpuRbeFinish(h, label), label);
    }
}

public sealed class BrowserGpuCanvasContext : IGpuCanvasContext
{
    private readonly IBrowserBridge _bridge;
    private readonly bool _ownsHandle;
    private int _handle;
    private BrowserGpuDevice? _device;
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
        var device = GpuUnwrap.Unwrap<BrowserGpuDevice>(configuration.Device);
        ReleaseCurrentTexture();
        _bridge.GpuCanvasConfigure(_handle, BrowserGpuJson.WriteCanvasConfiguration(device.Handle, configuration));
        _device = device;
        _configuration = configuration;
    }

    public void Unconfigure()
    {
        ReleaseCurrentTexture();
        if (_handle != 0) _bridge.GpuCanvasUnconfigure(_handle);
        _configuration = null;
        _device = null;
    }

    public GpuCanvasConfiguration? GetConfiguration() => _configuration;

    /// <summary>Acquires from the browser on every call (a main-thread canvas texture expires with its frame) and releases the previous texture and its views; <see cref="Present"/> releases it too.</summary>
    public IGpuTexture GetCurrentTexture()
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        if (_device is null) throw new InvalidOperationException("getCurrentTexture: context is not configured");
        ReleaseCurrentTexture();
        var (texHandle, w, h, fmt, usage) = BrowserGpuJson.ParseCanvasTexture(_bridge.GpuCanvasGetCurrentTexture(_handle));
        return _current = new BrowserGpuTexture(_device, texHandle, new GpuTextureDescriptor { Size = new(w, h), Format = fmt, Usage = usage });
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

    private void UpdateCachedMetrics(BrowserCanvasMetrics metrics)
    {
        if (_disposed) return;
        _metrics = metrics;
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
