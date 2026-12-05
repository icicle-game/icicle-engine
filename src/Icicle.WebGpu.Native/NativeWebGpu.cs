using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks.Sources;
using Icicle.Gpu;
using static Icicle.WebGpu.Native.NativeBindings;
using static Icicle.WebGpu.Native.NativeBinaryPackers;

namespace Icicle.WebGpu.Native;

public static class NativeWebGpu
{
    /// <summary>Creates a native WebGPU entry backed by wgpu-native (Vulkan).</summary>
    public static INativeGpu CreateNativeGpu(GpuAdapterPreference adapter = GpuAdapterPreference.Hardware) =>
        new NativeGpu(adapter == GpuAdapterPreference.Software);
}

public sealed class NativeGpu : INativeGpu
{
    private readonly bool _defaultForceFallback;
    private ulong _instance;

    internal NativeGpu(bool forceFallback)
    {
        _defaultForceFallback = forceFallback;
        _instance = icicle_wgpu_create_instance();
        if (_instance == 0)
            throw new GpuException("Failed to create native WebGPU instance.");
    }

    ~NativeGpu() => ReleaseHandle();

    public Task<IGpuAdapter?> RequestAdapterAsync(GpuRequestAdapterOptions? options = null)
    {
        var inst = Volatile.Read(ref _instance);
        if (inst == 0)
            throw new ObjectDisposedException(nameof(NativeGpu));

        var forceFallback = _defaultForceFallback || (options?.ForceFallbackAdapter ?? false);
        var powerPref = options?.PowerPreference switch
        {
            GpuPowerPreference.LowPower => 1,
            GpuPowerPreference.HighPerformance => 2,
            _ => 0,
        };

        var ptr = icicle_wgpu_request_adapter(inst, forceFallback ? 1 : 0, powerPref);
        if (ptr == 0)
            return Task.FromResult<IGpuAdapter?>(null);

        var raw = ReadTlsString(ptr);
        if (string.IsNullOrEmpty(raw) || raw == "null")
            return Task.FromResult<IGpuAdapter?>(null);

        var parsed = NativeJson.ParseAdapter(raw);
        if (parsed.Handle == 0)
            return Task.FromResult<IGpuAdapter?>(null);

        return Task.FromResult<IGpuAdapter?>(
            new NativeGpuAdapter(parsed.Handle, parsed.Info, parsed.Features, parsed.Limits));
    }

    public GpuTextureFormat GetPreferredCanvasFormat() => GpuTextureFormat.Bgra8Unorm;

    public IGpuCanvasContext CreateCanvasContext(NativeWindowHandle window)
    {
        var inst = Volatile.Read(ref _instance);
        if (inst == 0)
            throw new ObjectDisposedException(nameof(NativeGpu));

        var handle = icicle_wgpu_create_surface(
            inst,
            window.Kind,
            window.DisplayHandle ?? string.Empty,
            window.WindowHandle);
        if (handle == 0)
        {
            var err = ReadTlsString(icicle_wgpu_last_error());
            throw new GpuException(string.IsNullOrEmpty(err) ? "createCanvasContext failed" : err);
        }
        return new NativeCanvasContext(handle);
    }

    public void Dispose()
    {
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _instance, 0);
        if (h != 0)
            icicle_wgpu_instance_release(h);
    }
}

public sealed class NativeGpuAdapter : IGpuAdapter
{
    private ulong _handle;

    public IReadOnlySet<string> Features { get; }
    public GpuLimits Limits { get; }
    public GpuAdapterInfo Info { get; }

    internal NativeGpuAdapter(ulong handle, GpuAdapterInfo info, HashSet<string> features, GpuLimits limits)
    {
        _handle = handle;
        Info = info;
        Features = features;
        Limits = limits;
    }

    ~NativeGpuAdapter() => ReleaseHandle();

    public Task<IGpuDevice> RequestDeviceAsync(GpuDeviceDescriptor? descriptor = null)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0)
            throw new ObjectDisposedException(nameof(NativeGpuAdapter));

        var json = NativeJson.WriteRequestDeviceDescriptor(descriptor);
        var ptr = icicle_wgpu_adapter_request_device(h, json);
        if (ptr == 0)
        {
            var err = ReadTlsString(icicle_wgpu_last_error());
            if (err.StartsWith("TYPE_ERROR:", StringComparison.Ordinal))
                throw new ArgumentException(err.Substring("TYPE_ERROR:".Length));
            if (err.StartsWith("OPERATION_ERROR:", StringComparison.Ordinal))
                throw new GpuException(err.Substring("OPERATION_ERROR:".Length));
            throw new GpuException(string.IsNullOrEmpty(err) ? "requestDevice failed" : err);
        }

        var raw = ReadTlsString(ptr);
        var parsed = NativeJson.ParseDevice(raw);
        var device = new NativeGpuDevice(
            parsed.Handle,
            parsed.State,
            parsed.Queue,
            parsed.TimestampPeriod,
            parsed.Features,
            parsed.Limits,
            parsed.Info,
            descriptor?.Label ?? string.Empty);
        return Task.FromResult<IGpuDevice>(device);
    }

    public void Dispose()
    {
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
            icicle_wgpu_adapter_release(h);
    }
}

public sealed class NativeGpuDevice : INativeGpuDevice
{
    private const int MaxPooledWaiters = 64;

    private static readonly NativeJson.AsyncPollResult OkResult = new(true, true, 0, 1, string.Empty);
    private static readonly NativeJson.AsyncPollResult DestroyedResult = new(true, false, 0, 0, "Device destroyed", Aborted: true);

    private sealed class AsyncOpWaiter(NativeGpuDevice owner) : IValueTaskSource<NativeJson.AsyncPollResult>
    {
        private ManualResetValueTaskSourceCore<NativeJson.AsyncPollResult> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public ulong OpHandle;
        public Action? OnAbort;
        public bool ResolveOnDestroy;

        public ValueTask<NativeJson.AsyncPollResult> Arm(ulong opHandle, Action? onAbort, bool resolveOnDestroy)
        {
            OpHandle = opHandle;
            OnAbort = onAbort;
            ResolveOnDestroy = resolveOnDestroy;
            return new ValueTask<NativeJson.AsyncPollResult>(this, _core.Version);
        }

        public void Complete(in NativeJson.AsyncPollResult result) => _core.SetResult(result);

        public NativeJson.AsyncPollResult GetResult(short token)
        {
            var result = _core.GetResult(token);
            _core.Reset();
            OpHandle = 0;
            OnAbort = null;
            ResolveOnDestroy = false;
            owner.ReturnWaiter(this);
            return result;
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    private readonly Lock _pollLock = new();
    private readonly List<AsyncOpWaiter> _pendingOps = [];
    private readonly Stack<AsyncOpWaiter> _waiterPool = new();
    private readonly Timer _pollTimer;
    private readonly TaskCompletionSource<GpuDeviceLostInfo> _lostTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly NativeGpuQueue _queue;
    private List<(AsyncOpWaiter Op, NativeJson.AsyncPollResult Result)>? _settledScratch;

    private ulong _handle;
    private ulong _stateHandle;
    private bool _destroyed;
    private bool _disposed;
    private bool _timerArmed;
    private int _pollBackoffMs = 1;
    private int _pollQueued;

    public string Label { get; set; }
    public IReadOnlySet<string> Features { get; }
    public GpuLimits Limits { get; }
    public GpuAdapterInfo AdapterInfo { get; }
    public IGpuQueue Queue => _queue;
    public Task<GpuDeviceLostInfo> Lost => _lostTcs.Task;
    public event Action<GpuError>? UncapturedError;

    internal bool IsDestroyed => Volatile.Read(ref _destroyed);
    internal ulong Handle => Volatile.Read(ref _handle);
    internal ulong StateHandle => Volatile.Read(ref _stateHandle);

    internal NativeGpuDevice(
        ulong handle,
        ulong stateHandle,
        ulong queueHandle,
        double timestampPeriod,
        HashSet<string> features,
        GpuLimits limits,
        GpuAdapterInfo info,
        string label)
    {
        _handle = handle;
        _stateHandle = stateHandle;
        Label = label;
        Features = features;
        Limits = limits;
        AdapterInfo = info;
        _queue = new NativeGpuQueue(this, queueHandle, timestampPeriod);
        _pollTimer = new Timer(OnPollTimer, this, Timeout.Infinite, Timeout.Infinite);
    }

    ~NativeGpuDevice() => ReleaseNativeHandles();

    private void ReturnWaiter(AsyncOpWaiter waiter)
    {
        lock (_pollLock)
        {
            if (!_disposed && _waiterPool.Count < MaxPooledWaiters)
                _waiterPool.Push(waiter);
        }
    }

    private static void OnPollTimer(object? state)
    {
        var dev = (NativeGpuDevice)state!;
        int delay;
        lock (dev._pollLock)
        {
            dev._timerArmed = false;
            delay = dev._pollBackoffMs;
            dev._pollBackoffMs = Math.Min(4, delay * 2);
        }
        dev.PollOnce(nextDelayMs: delay);
    }

    /// <summary>Runs one non-blocking poll across all pending async ops, flushes pending error/lost events, and defers the fallback timer.</summary>
    public bool Poll()
    {
        lock (_pollLock)
        {
            if (_timerArmed && !_disposed)
            {
                _timerArmed = false;
                _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }
        var progressed = PollOnce(nextDelayMs: 4);
        if (!progressed)
            DrainEvents();
        return progressed;
    }

    private bool PollOnce(int nextDelayMs)
    {
        List<(AsyncOpWaiter Op, NativeJson.AsyncPollResult Result)>? settled = null;

        lock (_pollLock)
        {
            if (_destroyed || _handle == 0 || _pendingOps.Count == 0)
            {
                if (_timerArmed && !_disposed)
                {
                    _timerArmed = false;
                    _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
                }
                return false;
            }

            icicle_wgpu_device_poll(_handle, 0);

            var writeIdx = 0;
            for (var i = 0; i < _pendingOps.Count; i++)
            {
                var op = _pendingOps[i];
                var status = icicle_wgpu_async_status(op.OpHandle);
                if (status == 0)
                {
                    _pendingOps[writeIdx++] = op;
                    continue;
                }

                NativeJson.AsyncPollResult res;
                if (status == 1)
                {
                    res = OkResult;
                }
                else
                {
                    var json = ReadTlsString(icicle_wgpu_async_poll(op.OpHandle));
                    res = NativeJson.ParseAsyncPoll(json);
                    if (!res.Done)
                    {
                        _pendingOps[writeIdx++] = op;
                        continue;
                    }
                }

                settled ??= Interlocked.Exchange(ref _settledScratch, null) ?? [];
                settled.Add((op, res));
            }
            if (writeIdx < _pendingOps.Count)
            {
                _pendingOps.RemoveRange(writeIdx, _pendingOps.Count - writeIdx);
                _pollBackoffMs = 1;
            }

            if (_pendingOps.Count > 0)
            {
                if (!_timerArmed && !_disposed)
                {
                    _timerArmed = true;
                    _pollTimer.Change(nextDelayMs, Timeout.Infinite);
                }
            }
            else if (_timerArmed && !_disposed)
            {
                _timerArmed = false;
                _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        if (settled is null) return false;
        for (var i = 0; i < settled.Count; i++)
            settled[i].Op.Complete(settled[i].Result);
        settled.Clear();
        Interlocked.CompareExchange(ref _settledScratch, settled, null);
        DrainEvents();
        return true;
    }

    internal ValueTask<NativeJson.AsyncPollResult> WaitAsyncOp(
        ulong opHandle,
        Action? onAbort = null,
        bool resolveOnDestroy = false)
    {
        if (onAbort is null && !IsDestroyed && icicle_wgpu_async_status(opHandle) == 1)
            return new ValueTask<NativeJson.AsyncPollResult>(OkResult);

        ValueTask<NativeJson.AsyncPollResult> task = default;
        bool destroyedNow;
        lock (_pollLock)
        {
            destroyedNow = _destroyed || _handle == 0;
            if (!destroyedNow)
            {
                var waiter = _waiterPool.Count > 0 ? _waiterPool.Pop() : new AsyncOpWaiter(this);
                task = waiter.Arm(opHandle, onAbort, resolveOnDestroy);
                _pendingOps.Add(waiter);
                _pollBackoffMs = 1;
                if (onAbort is not null && !_timerArmed)
                {
                    _timerArmed = true;
                    _pollTimer.Change(1, Timeout.Infinite);
                }
            }
        }

        if (destroyedNow)
        {
            onAbort?.Invoke();
            return new ValueTask<NativeJson.AsyncPollResult>(resolveOnDestroy ? OkResult : DestroyedResult);
        }

        if (onAbort is null)
            ScheduleAsyncPoll();
        return task;
    }

    private void ScheduleAsyncPoll()
    {
        if (Interlocked.CompareExchange(ref _pollQueued, 1, 0) != 0)
            return;
        ThreadPool.UnsafeQueueUserWorkItem(static dev =>
        {
            Volatile.Write(ref dev._pollQueued, 0);
            dev.PollOnce(nextDelayMs: 1);
        }, this, preferLocal: false);
    }

    internal void DrainEvents()
    {
        List<GpuError>? errors = null;
        GpuDeviceLostInfo? lostInfo = null;

        lock (_pollLock)
        {
            if (_stateHandle == 0) return;
            var flags = icicle_wgpu_device_has_pending_events(_stateHandle);
            if (flags == 0) return;

            if ((flags & 1) != 0)
            {
                var raw = ReadTlsString(icicle_wgpu_device_drain_errors(_stateHandle));
                if (!string.IsNullOrEmpty(raw) && raw != "[]")
                    errors = NativeJson.ParseErrors(raw);
            }
            if ((flags & 2) != 0 && !_lostTcs.Task.IsCompleted)
            {
                var raw = ReadTlsString(icicle_wgpu_device_poll_lost(_stateHandle));
                if (!string.IsNullOrEmpty(raw))
                    lostInfo = NativeJson.ParseLost(raw);
            }
        }

        if (errors is not null)
        {
            var handler = UncapturedError;
            if (handler is not null)
            {
                for (var i = 0; i < errors.Count; i++)
                    handler(errors[i]);
            }
        }
        if (lostInfo is not null)
            _lostTcs.TrySetResult(lostInfo);
    }

    public NativeVulkanHandles? GetVulkanHandles()
    {
        lock (_pollLock)
        {
            if (_destroyed || _handle == 0) return null;
            var raw = ReadTlsString(icicle_wgpu_device_get_vulkan_handles(_handle, _stateHandle));
            return NativeJson.ParseVulkanHandles(raw);
        }
    }

    public void PushErrorScope(GpuErrorFilter filter)
    {
        var h = Handle;
        if (h == 0) return;
        icicle_wgpu_device_push_error_scope(h, filter.ToWebGpuString());
    }

    public async Task<GpuError?> PopErrorScopeAsync()
    {
        var op = icicle_wgpu_device_pop_error_scope(Handle);
        var res = await WaitAsyncOp(op, onAbort: null, resolveOnDestroy: true).ConfigureAwait(false);
        if (res.ErrorType <= 1) return null;
        var kind = res.ErrorType switch
        {
            3 => GpuErrorType.OutOfMemory,
            4 => GpuErrorType.Internal,
            _ => GpuErrorType.Validation,
        };
        return new GpuError(kind, res.Message);
    }

    public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor)
    {
        var h = icicle_wgpu_device_create_buffer(
            Handle,
            descriptor.Size,
            (ulong)descriptor.Usage,
            descriptor.MappedAtCreation ? 1 : 0,
            descriptor.Label);
        return new NativeGpuBuffer(this, h, descriptor.Size, descriptor.Usage, descriptor.MappedAtCreation, descriptor.Label);
    }

    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor)
    {
        var json = NativeJson.WriteTextureDescriptor(descriptor);
        var h = icicle_wgpu_device_create_texture(Handle, json);
        return new NativeGpuTexture(h, descriptor, owned: true, ephemeralViews: null);
    }

    public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null)
    {
        var h = icicle_wgpu_device_create_sampler(Handle, NativeJson.WriteSamplerDescriptor(descriptor));
        return new NativeGpuSampler(h, descriptor?.Label ?? string.Empty);
    }

    public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor)
    {
        var h = icicle_wgpu_device_create_bind_group_layout(Handle, NativeJson.WriteBindGroupLayoutDescriptor(descriptor));
        return new NativeGpuBindGroupLayout(h, descriptor.Label);
    }

    public unsafe IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor)
    {
        var count = descriptor.BindGroupLayouts.Count;
        ulong h;
        if (count == 0)
        {
            h = icicle_wgpu_device_create_pipeline_layout(Handle, 0, null, descriptor.Label);
        }
        else if (count <= 16)
        {
            Span<ulong> stack = stackalloc ulong[count];
            for (var i = 0; i < count; i++)
                stack[i] = GpuUnwrap.Unwrap<NativeGpuBindGroupLayout>(descriptor.BindGroupLayouts[i]).Handle;
            fixed (ulong* p = stack)
                h = icicle_wgpu_device_create_pipeline_layout(Handle, (uint)count, p, descriptor.Label);
        }
        else
        {
            var heap = new ulong[count];
            for (var i = 0; i < count; i++)
                heap[i] = GpuUnwrap.Unwrap<NativeGpuBindGroupLayout>(descriptor.BindGroupLayouts[i]).Handle;
            fixed (ulong* p = heap)
                h = icicle_wgpu_device_create_pipeline_layout(Handle, (uint)count, p, descriptor.Label);
        }
        return new NativeGpuPipelineLayout(h, descriptor.Label);
    }

    public unsafe IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor)
    {
        var entries = descriptor.Entries;
        var count = entries.Count;
        var layoutHandle = GpuUnwrap.Unwrap<NativeGpuBindGroupLayout>(descriptor.Layout).Handle;
        ulong h;

        if (count == 0)
        {
            h = icicle_wgpu_device_create_bind_group_bin(Handle, layoutHandle, 0, null, descriptor.Label);
        }
        else if (count <= 32)
        {
            Span<PackedBindGroupItem> items = stackalloc PackedBindGroupItem[count];
            Span<ulong> packed = stackalloc ulong[count * BindGroupWordsPerEntry];
            FillBindGroupItems(entries, items);
            PackBindGroupItems(items, packed);
            fixed (ulong* p = packed)
                h = icicle_wgpu_device_create_bind_group_bin(Handle, layoutHandle, (uint)count, p, descriptor.Label);
        }
        else
        {
            var items = new PackedBindGroupItem[count];
            var packed = new ulong[count * BindGroupWordsPerEntry];
            FillBindGroupItems(entries, items);
            PackBindGroupItems(items, packed);
            fixed (ulong* p = packed)
                h = icicle_wgpu_device_create_bind_group_bin(Handle, layoutHandle, (uint)count, p, descriptor.Label);
        }

        return new NativeGpuBindGroup(h, descriptor.Label);
    }

    private static void FillBindGroupItems(IReadOnlyList<GpuBindGroupEntry> entries, Span<PackedBindGroupItem> items)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Buffer is not null)
            {
                items[i] = new PackedBindGroupItem(
                    e.Binding, 1u, GpuUnwrap.Unwrap<NativeGpuBuffer>(e.Buffer).Handle, e.Offset, e.Size ?? WholeSize);
            }
            else if (e.Sampler is not null)
            {
                items[i] = new PackedBindGroupItem(
                    e.Binding, 2u, GpuUnwrap.Unwrap<NativeGpuSampler>(e.Sampler).Handle);
            }
            else if (e.TextureView is not null)
            {
                items[i] = new PackedBindGroupItem(
                    e.Binding, 3u, GpuUnwrap.Unwrap<NativeGpuTextureView>(e.TextureView).Handle);
            }
            else
            {
                throw new ArgumentException($"BindGroup entry for binding {e.Binding} must specify Buffer, Sampler, or TextureView.");
            }
        }
    }

    public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor)
    {
        PushErrorScope(GpuErrorFilter.Validation);
        var h = icicle_wgpu_device_create_shader_module(Handle, descriptor.Code, descriptor.Label);
        var errorTask = PopErrorScopeAsync();
        return new NativeGpuShaderModule(h, descriptor.Label, descriptor.Code, errorTask);
    }

    public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor)
    {
        var layoutH = descriptor.Layout is null ? 0UL : GpuUnwrap.Unwrap<NativeGpuPipelineLayout>(descriptor.Layout).Handle;
        var moduleH = GpuUnwrap.Unwrap<NativeGpuShaderModule>(descriptor.Compute.Module).Handle;
        var json = NativeJson.WriteComputePipelineDescriptor(descriptor, layoutH, moduleH);
        var h = icicle_wgpu_device_create_compute_pipeline(Handle, json);
        return new NativeGpuComputePipeline(h, descriptor.Label);
    }

    public async Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor)
    {
        PushErrorScope(GpuErrorFilter.Validation);
        var pipe = CreateComputePipeline(descriptor);
        var err = await PopErrorScopeAsync().ConfigureAwait(false);
        if (err is not null)
        {
            pipe.Dispose();
            throw new GpuPipelineException(err.Message, "validation");
        }
        return pipe;
    }

    public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor)
    {
        var layoutH = descriptor.Layout is null ? 0UL : GpuUnwrap.Unwrap<NativeGpuPipelineLayout>(descriptor.Layout).Handle;
        var vertH = GpuUnwrap.Unwrap<NativeGpuShaderModule>(descriptor.Vertex.Module).Handle;
        var fragH = descriptor.Fragment is null ? 0UL : GpuUnwrap.Unwrap<NativeGpuShaderModule>(descriptor.Fragment.Module).Handle;
        var json = NativeJson.WriteRenderPipelineDescriptor(descriptor, layoutH, vertH, fragH);
        var h = icicle_wgpu_device_create_render_pipeline(Handle, json);
        return new NativeGpuRenderPipeline(h, descriptor.Label);
    }

    public async Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor)
    {
        PushErrorScope(GpuErrorFilter.Validation);
        var pipe = CreateRenderPipeline(descriptor);
        var err = await PopErrorScopeAsync().ConfigureAwait(false);
        if (err is not null)
        {
            pipe.Dispose();
            throw new GpuPipelineException(err.Message, "validation");
        }
        return pipe;
    }

    public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var h = icicle_wgpu_device_create_command_encoder(Handle, label);
        return new NativeGpuCommandEncoder(h, label);
    }

    public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor)
    {
        var h = icicle_wgpu_device_create_render_bundle_encoder(
            Handle, NativeJson.WriteRenderBundleEncoderDescriptor(descriptor));
        return new NativeGpuRenderBundleEncoder(h, descriptor.Label);
    }

    public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor)
    {
        var h = icicle_wgpu_device_create_query_set(
            Handle, descriptor.Type.ToWebGpuString(), descriptor.Count, descriptor.Label);
        return new NativeGpuQuerySet(h, descriptor.Type, descriptor.Count, descriptor.Label);
    }

    public void Destroy()
    {
        AsyncOpWaiter[] pending;
        lock (_pollLock)
        {
            if (_destroyed) return;
            _destroyed = true;
            _disposed = true;
            _timerArmed = false;
            _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
            pending = [.. _pendingOps];
            _pendingOps.Clear();
            _waiterPool.Clear();
            if (_handle != 0)
                icicle_wgpu_device_destroy(_handle, _stateHandle);
        }
        _pollTimer.Dispose();

        for (var i = 0; i < pending.Length; i++)
        {
            var op = pending[i];
            var resolveOnDestroy = op.ResolveOnDestroy;
            op.OnAbort?.Invoke();
            op.Complete(resolveOnDestroy ? OkResult : DestroyedResult);
        }

        DrainEvents();
        _lostTcs.TrySetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Destroyed, "Device was destroyed"));
    }

    public void Dispose()
    {
        Destroy();
        _queue.Dispose();
        lock (_pollLock)
        {
            _disposed = true;
            _timerArmed = false;
        }
        _pollTimer.Dispose();
        ReleaseNativeHandles();
        GC.SuppressFinalize(this);
    }

    private void ReleaseNativeHandles()
    {
        ulong h;
        ulong s;
        lock (_pollLock)
        {
            h = _handle;
            s = _stateHandle;
            _handle = 0;
            _stateHandle = 0;
        }
        if (h != 0 || s != 0)
            icicle_wgpu_device_release(h, s);
    }
}

public sealed class NativeGpuQueue : IGpuQueue
{
    private readonly NativeGpuDevice _device;
    private ulong _handle;

    public double TimestampPeriod { get; }

    internal NativeGpuQueue(NativeGpuDevice device, ulong handle, double timestampPeriod)
    {
        _device = device;
        _handle = handle;
        TimestampPeriod = timestampPeriod > 0 ? timestampPeriod : 1.0;
    }

    ~NativeGpuQueue() => ReleaseHandle();

    public unsafe void Submit(ReadOnlySpan<IGpuCommandBuffer> commandBuffers)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0) return;
        var count = commandBuffers.Length;
        if (count == 0)
        {
            icicle_wgpu_queue_submit(h, 0, null);
        }
        else if (count <= 16)
        {
            Span<ulong> stack = stackalloc ulong[count];
            for (var i = 0; i < count; i++)
                stack[i] = GpuUnwrap.Unwrap<NativeGpuCommandBuffer>(commandBuffers[i]).Handle;
            fixed (ulong* p = stack)
                icicle_wgpu_queue_submit(h, (uint)count, p);
        }
        else
        {
            var heap = new ulong[count];
            for (var i = 0; i < count; i++)
                heap[i] = GpuUnwrap.Unwrap<NativeGpuCommandBuffer>(commandBuffers[i]).Handle;
            fixed (ulong* p = heap)
                icicle_wgpu_queue_submit(h, (uint)count, p);
        }
        _device.DrainEvents();
    }

    public unsafe void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle;
        fixed (byte* p = data)
            icicle_wgpu_queue_write_buffer(h, bufH, bufferOffset, p, (ulong)data.Length);
    }

    public unsafe void WriteTexture(
        in GpuTexelCopyTextureInfo destination,
        ReadOnlySpan<byte> data,
        in GpuTexelCopyBufferLayout dataLayout,
        GpuExtent3D size)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0) return;
        var texH = GpuUnwrap.Unwrap<NativeGpuTexture>(destination.Texture).Handle;
        fixed (byte* p = data)
        {
            icicle_wgpu_queue_write_texture(
                h,
                texH,
                destination.MipLevel,
                destination.Origin.X,
                destination.Origin.Y,
                destination.Origin.Z,
                destination.Aspect.ToWebGpuString(),
                p,
                (ulong)data.Length,
                dataLayout.Offset,
                dataLayout.BytesPerRow ?? 0u,
                dataLayout.RowsPerImage ?? 0u,
                size.Width,
                size.Height,
                size.DepthOrArrayLayers);
        }
    }

    public async Task OnSubmittedWorkDoneAsync()
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0 || _device.IsDestroyed) return;
        var op = icicle_wgpu_queue_on_submitted_work_done(h);
        var res = await _device.WaitAsyncOp(op, onAbort: null, resolveOnDestroy: true).ConfigureAwait(false);
        if (!res.Ok)
            throw new GpuException(string.IsNullOrEmpty(res.Message) ? "queue.onSubmittedWorkDone failed" : res.Message);
    }

    public void Dispose()
    {
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
            icicle_wgpu_queue_release(h);
    }
}

public sealed class NativeGpuBuffer : IGpuBuffer
{
    private readonly NativeGpuDevice _device;
    private readonly Lock _mapLock = new();
    private ulong _handle;
    private GpuMapMode _mapMode;
    private ulong _mapOffset;
    private ulong _mapSize;
    private long _mapGen;
    private bool _destroyed;
    private List<NativeMappedMemory>? _mappedRanges;

    public string Label { get; set; }
    public ulong Size { get; }
    public GpuBufferUsage Usage { get; }
    public GpuBufferMapState MapState { get; private set; }

    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuBuffer(
        NativeGpuDevice device,
        ulong handle,
        ulong size,
        GpuBufferUsage usage,
        bool mappedAtCreation,
        string label)
    {
        _device = device;
        _handle = handle;
        Size = size;
        Usage = usage;
        Label = label;
        if (mappedAtCreation)
        {
            MapState = GpuBufferMapState.Mapped;
            _mapMode = GpuMapMode.Write;
            _mapOffset = 0;
            _mapSize = size;
        }
        else
        {
            MapState = GpuBufferMapState.Unmapped;
        }
    }

    ~NativeGpuBuffer() => ReleaseHandle();

    public async Task MapAsync(GpuMapMode mode, ulong offset = 0, ulong? size = null)
    {
        if (mode is not (GpuMapMode.Read or GpuMapMode.Write))
            throw new GpuException($"Invalid GpuMapMode ({mode}): must be Read or Write.");

        long gen;
        ulong actualSize;
        ulong handle;
        lock (_mapLock)
        {
            if (_destroyed || _device.IsDestroyed || _handle == 0)
                throw new GpuAbortException("Buffer or device was destroyed.");
            if (MapState != GpuBufferMapState.Unmapped)
                throw new GpuException("Buffer is already mapped or pending.");

            actualSize = size ?? (Size - offset);
            gen = ++_mapGen;
            MapState = GpuBufferMapState.Pending;
            handle = _handle;
        }

        var op = icicle_wgpu_buffer_map_async(handle, (ulong)mode, offset, actualSize);
        try
        {
            var res = await _device.WaitAsyncOp(op, () =>
            {
                lock (_mapLock)
                {
                    if (_mapGen == gen && MapState == GpuBufferMapState.Pending)
                        MapState = GpuBufferMapState.Unmapped;
                }
            }).ConfigureAwait(false);

            lock (_mapLock)
            {
                if (_destroyed || _mapGen != gen)
                    throw new GpuAbortException("Buffer was unmapped or destroyed before MapAsync resolved.");
                if (!res.Ok)
                {
                    MapState = GpuBufferMapState.Unmapped;
                    var msg = string.IsNullOrEmpty(res.Message) ? "buffer.mapAsync failed" : res.Message;
                    if (res.Aborted) throw new GpuAbortException(msg);
                    throw new GpuException(msg);
                }
                if (MapState != GpuBufferMapState.Pending)
                    throw new GpuAbortException("Buffer was unmapped or destroyed before MapAsync resolved.");

                MapState = GpuBufferMapState.Mapped;
                _mapMode = mode;
                _mapOffset = offset;
                _mapSize = actualSize;
            }
        }
        catch
        {
            lock (_mapLock)
            {
                if (_mapGen == gen && MapState == GpuBufferMapState.Pending)
                    MapState = GpuBufferMapState.Unmapped;
            }
            throw;
        }
    }

    public unsafe Span<byte> GetMappedRange(ulong offset = 0, ulong? size = null)
    {
        var ptr = GetMappedPointer(offset, size, out var len);
        return len == 0 ? Span<byte>.Empty : new Span<byte>(ptr, len);
    }

    public unsafe Memory<byte> GetMappedMemory(ulong offset = 0, ulong? size = null)
    {
        var ptr = GetMappedPointer(offset, size, out var len);
        if (len == 0) return Memory<byte>.Empty;
        var manager = new NativeMappedMemory(ptr, len);
        lock (_mapLock)
        {
            if (MapState != GpuBufferMapState.Mapped)
                throw new GpuException("Buffer is not mapped.");
            _mappedRanges ??= [];
            _mappedRanges.Add(manager);
        }
        return manager.Memory;
    }

    private unsafe void* GetMappedPointer(ulong offset, ulong? size, out int length)
    {
        ulong handle;
        ulong actualSize;
        int isReadOnly;
        lock (_mapLock)
        {
            if (MapState != GpuBufferMapState.Mapped)
                throw new GpuException("Buffer is not mapped.");
            actualSize = size ?? (_mapOffset + _mapSize - offset);
            if (actualSize == 0)
            {
                length = 0;
                return null;
            }
            handle = _handle;
            isReadOnly = _mapMode == GpuMapMode.Read ? 1 : 0;
        }

        var raw = icicle_wgpu_buffer_get_mapped_range(handle, offset, actualSize, isReadOnly);
        if (raw is null)
            throw new GpuException("getMappedRange returned null pointer.");
        length = checked((int)actualSize);
        return raw;
    }

    public void Unmap()
    {
        lock (_mapLock)
        {
            _mapGen++;
            InvalidateMappedRangesLocked();
            if (_handle != 0 && MapState != GpuBufferMapState.Unmapped)
                icicle_wgpu_buffer_unmap(_handle);
            MapState = GpuBufferMapState.Unmapped;
            _mapMode = GpuMapMode.None;
            _mapOffset = 0;
            _mapSize = 0;
        }
    }

    public void Destroy()
    {
        lock (_mapLock)
        {
            _destroyed = true;
            _mapGen++;
            InvalidateMappedRangesLocked();
            MapState = GpuBufferMapState.Unmapped;
            if (_handle != 0)
                icicle_wgpu_buffer_destroy(_handle);
        }
    }

    public void Dispose()
    {
        Destroy();
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    private void InvalidateMappedRangesLocked()
    {
        if (_mappedRanges is null) return;
        for (var i = 0; i < _mappedRanges.Count; i++)
            _mappedRanges[i].Invalidate();
        _mappedRanges.Clear();
    }

    private void ReleaseHandle()
    {
        ulong h;
        lock (_mapLock)
        {
            h = _handle;
            _handle = 0;
        }
        if (h != 0)
            icicle_wgpu_buffer_release(h);
    }
}

public sealed class NativeGpuTextureView : INativeGpuTextureView
{
    private readonly bool _ownedByParent;
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuTextureView(ulong handle, string label, bool ownedByParent = false)
    {
        _handle = handle;
        Label = label;
        _ownedByParent = ownedByParent;
    }

    ~NativeGpuTextureView() => ReleaseHandle();

    public ulong GetVulkanImageView()
    {
        var h = Handle;
        return h == 0 ? 0 : icicle_wgpu_texture_view_get_vulkan_image_view(h);
    }

    public void Dispose()
    {
        if (_ownedByParent) return;
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    internal void DisposeOwned()
    {
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
            icicle_wgpu_texture_view_release(h);
    }
}

public sealed class NativeGpuTexture : INativeGpuTexture
{
    private readonly bool _owned;
    private readonly List<NativeGpuTextureView>? _ephemeralViews;
    private NativeGpuTextureView? _defaultView;
    private ulong _handle;
    private bool _destroyed;

    public string Label { get; set; }
    public uint Width { get; }
    public uint Height { get; }
    public uint DepthOrArrayLayers { get; }
    public uint MipLevelCount { get; }
    public uint SampleCount { get; }
    public GpuTextureDimension Dimension { get; }
    public GpuTextureFormat Format { get; }
    public GpuTextureUsage Usage { get; }

    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuTexture(
        ulong handle,
        GpuTextureDescriptor desc,
        bool owned,
        List<NativeGpuTextureView>? ephemeralViews)
    {
        _handle = handle;
        _owned = owned;
        _ephemeralViews = ephemeralViews;
        Label = desc.Label;
        Width = desc.Size.Width;
        Height = desc.Size.Height;
        DepthOrArrayLayers = desc.Size.DepthOrArrayLayers;
        MipLevelCount = desc.MipLevelCount;
        SampleCount = desc.SampleCount;
        Dimension = desc.Dimension;
        Format = desc.Format;
        Usage = desc.Usage;
        if (!owned)
            GC.SuppressFinalize(this);
    }

    ~NativeGpuTexture() => ReleaseHandle();

    private static bool IsDefaultDescriptor(GpuTextureViewDescriptor? d) =>
        d is null || (string.IsNullOrEmpty(d.Label) && d.Format is null && d.Dimension is null &&
            d.BaseMipLevel == 0 && d.MipLevelCount is null && d.BaseArrayLayer == 0 &&
            d.ArrayLayerCount is null && d.Aspect == GpuTextureAspect.All && d.Usage == GpuTextureUsage.None);

    public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null)
    {
        var h = Handle;
        if (IsDefaultDescriptor(descriptor) && !Volatile.Read(ref _destroyed) && h != 0)
        {
            var cached = Volatile.Read(ref _defaultView);
            if (cached is not null)
                return cached;

            var defaultH = icicle_wgpu_texture_create_view_default(h);
            var created = new NativeGpuTextureView(defaultH, string.Empty, ownedByParent: true);
            var existing = Interlocked.CompareExchange(ref _defaultView, created, null);
            if (existing is not null)
            {
                created.DisposeOwned();
                return existing;
            }
            if (Volatile.Read(ref _destroyed) || Handle == 0)
            {
                if (Interlocked.CompareExchange(ref _defaultView, null, created) == created)
                    created.DisposeOwned();
                return created;
            }
            _ephemeralViews?.Add(created);
            return created;
        }

        ulong viewH;
        if (descriptor is null)
        {
            viewH = icicle_wgpu_texture_create_view_default(h);
        }
        else
        {
            viewH = icicle_wgpu_texture_create_view_bin(
                h,
                descriptor.Format?.ToWebGpuString(),
                descriptor.Dimension?.ToWebGpuString(),
                descriptor.BaseMipLevel,
                descriptor.MipLevelCount ?? 0xFFFFFFFFu,
                descriptor.BaseArrayLayer,
                descriptor.ArrayLayerCount ?? 0xFFFFFFFFu,
                EncodeAspectCode(descriptor.Aspect),
                (ulong)descriptor.Usage,
                descriptor.Label);
        }
        var view = new NativeGpuTextureView(viewH, descriptor?.Label ?? string.Empty);
        _ephemeralViews?.Add(view);
        return view;
    }

    public ulong GetVulkanImage()
    {
        if (Volatile.Read(ref _destroyed)) return 0;
        var h = Handle;
        return h == 0 ? 0 : icicle_wgpu_texture_get_vulkan_image(h);
    }

    internal void DetachSwapchain()
    {
        Volatile.Write(ref _destroyed, true);
        Interlocked.Exchange(ref _handle, 0);
        ReleaseDefaultView();
    }

    public void Destroy()
    {
        Volatile.Write(ref _destroyed, true);
        ReleaseDefaultView();
        var h = Handle;
        if (h != 0 && _owned)
            icicle_wgpu_texture_destroy(h);
    }

    public void Dispose()
    {
        if (_owned)
        {
            Destroy();
            ReleaseHandle();
            GC.SuppressFinalize(this);
        }
        else
        {
            DetachSwapchain();
        }
    }

    private void ReleaseDefaultView()
    {
        Interlocked.Exchange(ref _defaultView, null)?.DisposeOwned();
    }

    private void ReleaseHandle()
    {
        ReleaseDefaultView();
        if (!_owned) return;
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
            icicle_wgpu_texture_release(h);
    }
}

public sealed class NativeGpuSampler : IGpuSampler
{
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuSampler(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuSampler() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_sampler_release(h);
    }
}

public sealed class NativeGpuBindGroupLayout : IGpuBindGroupLayout
{
    private readonly bool _ownedByParent;
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuBindGroupLayout(ulong handle, string label, bool ownedByParent = false)
    {
        _handle = handle;
        Label = label;
        _ownedByParent = ownedByParent;
    }

    ~NativeGpuBindGroupLayout() => ReleaseHandle();

    public void Dispose()
    {
        if (_ownedByParent) return;
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    internal void DisposeOwned()
    {
        ReleaseHandle();
        GC.SuppressFinalize(this);
    }

    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_bgl_release(h);
    }
}

internal struct BindGroupLayoutCache
{
    private Lock? _lock;
    private NativeGpuBindGroupLayout?[]? _items;

    public NativeGpuBindGroupLayout GetOrAdd(ulong pipelineHandle, uint index, Func<ulong, uint, ulong> fetch)
    {
        if (pipelineHandle == 0 || index >= 64)
            return new NativeGpuBindGroupLayout(fetch(pipelineHandle, index), string.Empty);

        var items = Volatile.Read(ref _items);
        if (items is not null && index < (uint)items.Length)
        {
            var fast = Volatile.Read(ref items[index]);
            if (fast is not null)
                return fast;
        }

        var sync = Volatile.Read(ref _lock);
        if (sync is null)
        {
            var created = new Lock();
            sync = Interlocked.CompareExchange(ref _lock, created, null) ?? created;
        }

        lock (sync)
        {
            items = _items;
            if (items is not null && index < (uint)items.Length && items[index] is { } hit)
                return hit;

            var bgl = new NativeGpuBindGroupLayout(fetch(pipelineHandle, index), string.Empty, ownedByParent: true);
            var need = (int)index + 1;
            if (items is null || items.Length < need)
            {
                var next = new NativeGpuBindGroupLayout?[Math.Max(4, need)];
                items?.CopyTo(next, 0);
                next[index] = bgl;
                Volatile.Write(ref _items, next);
            }
            else
            {
                Volatile.Write(ref items[index], bgl);
            }
            return bgl;
        }
    }

    public void DisposeAll()
    {
        var items = Interlocked.Exchange(ref _items, null);
        if (items is null) return;
        for (var i = 0; i < items.Length; i++)
            Interlocked.Exchange(ref items[i], null)?.DisposeOwned();
    }
}

public sealed class NativeGpuPipelineLayout : IGpuPipelineLayout
{
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuPipelineLayout(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuPipelineLayout() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_pipeline_layout_release(h);
    }
}

public sealed class NativeGpuBindGroup : IGpuBindGroup
{
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuBindGroup(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuBindGroup() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_bg_release(h);
    }
}

public sealed partial class NativeGpuShaderModule : IGpuShaderModule
{
    [GeneratedRegex(@"┌─ [^:\s]*:(\d+):(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex NagaLocationRegex();

    private readonly Task<GpuCompilationInfo> _infoTask;
    private ulong _handle;

    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuShaderModule(ulong handle, string label, string code, Task<GpuError?> errorTask)
    {
        _handle = handle;
        Label = label;
        _infoTask = ResolveCompilationInfoAsync(errorTask, code);
    }

    ~NativeGpuShaderModule() => ReleaseHandle();

    public Task<GpuCompilationInfo> GetCompilationInfoAsync() => _infoTask;

    private static async Task<GpuCompilationInfo> ResolveCompilationInfoAsync(Task<GpuError?> errorTask, string code)
    {
        var err = await errorTask.ConfigureAwait(false);
        if (err is null || string.IsNullOrEmpty(err.Message))
            return GpuCompilationInfo.Empty;
        return new GpuCompilationInfo(ParseNagaMessages(err.Message, code));
    }

    internal static IReadOnlyList<GpuCompilationMessage> ParseNagaMessages(string errorMsg, string code)
    {
        var lineNum = 0;
        var linePos = 0;
        var offset = 0;
        var match = NagaLocationRegex().Match(errorMsg);
        if (match.Success &&
            int.TryParse(match.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out lineNum) &&
            int.TryParse(match.Groups[2].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out linePos))
        {
            var line = 1;
            var col = 1;
            var utf16 = 0;
            foreach (var rune in code.EnumerateRunes())
            {
                if (line == lineNum && col == linePos) break;
                if (rune.Value == '\n')
                {
                    line++;
                    col = 1;
                }
                else
                {
                    col++;
                }
                utf16 += rune.Utf16SequenceLength;
            }
            offset = utf16;
        }
        return [new GpuCompilationMessage(errorMsg, GpuCompilationMessageType.Error, lineNum, linePos, offset, 0)];
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_shader_module_release(h);
    }
}

public sealed class NativeGpuComputePipeline : IGpuComputePipeline
{
    private ulong _handle;
    private BindGroupLayoutCache _bgls;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuComputePipeline(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuComputePipeline() => ReleaseHandle();

    public IGpuBindGroupLayout GetBindGroupLayout(uint index) =>
        _bgls.GetOrAdd(Handle, index, static (h, i) => icicle_wgpu_compute_pipeline_get_bgl(h, i));

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        _bgls.DisposeAll();
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_compute_pipeline_release(h);
    }
}

public sealed class NativeGpuRenderPipeline : IGpuRenderPipeline
{
    private ulong _handle;
    private BindGroupLayoutCache _bgls;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuRenderPipeline(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuRenderPipeline() => ReleaseHandle();

    public IGpuBindGroupLayout GetBindGroupLayout(uint index) =>
        _bgls.GetOrAdd(Handle, index, static (h, i) => icicle_wgpu_render_pipeline_get_bgl(h, i));

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        _bgls.DisposeAll();
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_render_pipeline_release(h);
    }
}

public sealed class NativeGpuQuerySet : IGpuQuerySet
{
    private ulong _handle;
    public string Label { get; set; }
    public GpuQueryType Type { get; }
    public uint Count { get; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuQuerySet(ulong handle, GpuQueryType type, uint count, string label)
    {
        _handle = handle;
        Type = type;
        Count = count;
        Label = label;
    }

    ~NativeGpuQuerySet() => ReleaseHandle();

    public void Destroy()
    {
        var h = Handle;
        if (h != 0) icicle_wgpu_query_set_destroy(h);
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_query_set_release(h);
    }
}

public sealed class NativeGpuCommandBuffer : IGpuCommandBuffer
{
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuCommandBuffer(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuCommandBuffer() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_command_buffer_release(h);
    }
}

public sealed unsafe class NativeGpuCommandEncoder : INativeGpuCommandEncoder
{
    private ulong _handle;

    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuCommandEncoder(ulong handle, string label)
    {
        _handle = handle;
        Label = label;
    }

    ~NativeGpuCommandEncoder() => ReleaseHandle();

    public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor)
    {
        var colorList = descriptor.ColorAttachments;
        var colorCount = colorList.Count;
        var occlusionH = descriptor.OcclusionQuerySet is null
            ? 0UL
            : GpuUnwrap.Unwrap<NativeGpuQuerySet>(descriptor.OcclusionQuerySet).Handle;

        PackedTimestampWrites? ts = descriptor.TimestampWrites is { } tw
            ? new PackedTimestampWrites(
                GpuUnwrap.Unwrap<NativeGpuQuerySet>(tw.QuerySet).Handle,
                tw.BeginningOfPassWriteIndex,
                tw.EndOfPassWriteIndex)
            : null;

        PackedDepthAttachment? depth = descriptor.DepthStencilAttachment is { } d
            ? new PackedDepthAttachment(
                GpuUnwrap.Unwrap<NativeGpuTextureView>(d.View).Handle,
                d.DepthClearValue,
                d.StencilClearValue,
                d.DepthLoadOp,
                d.DepthStoreOp,
                d.StencilLoadOp,
                d.StencilStoreOp,
                d.DepthReadOnly,
                d.StencilReadOnly)
            : null;

        ulong passH;
        var byteLen = RenderPassByteLength(colorCount);
        if (colorCount <= 8)
        {
            Span<PackedColorAttachment> colors = stackalloc PackedColorAttachment[colorCount];
            FillColors(colorList, colors);
            Span<byte> buf = stackalloc byte[byteLen];
            PackRenderPass(buf, colors, depth, ts, occlusionH);
            fixed (byte* p = buf)
                passH = icicle_wgpu_encoder_begin_render_pass_bin(Handle, p, descriptor.Label);
        }
        else
        {
            var colors = new PackedColorAttachment[colorCount];
            FillColors(colorList, colors);
            var buf = new byte[byteLen];
            PackRenderPass(buf, colors, depth, ts, occlusionH);
            fixed (byte* p = buf)
                passH = icicle_wgpu_encoder_begin_render_pass_bin(Handle, p, descriptor.Label);
        }

        return new NativeGpuRenderPassEncoder(passH, descriptor.Label);
    }

    private static void FillColors(IReadOnlyList<GpuRenderPassColorAttachment> src, Span<PackedColorAttachment> dst)
    {
        for (var i = 0; i < src.Count; i++)
        {
            var c = src[i];
            dst[i] = new PackedColorAttachment(
                c.View is null ? 0UL : GpuUnwrap.Unwrap<NativeGpuTextureView>(c.View).Handle,
                c.ResolveTarget is null ? 0UL : GpuUnwrap.Unwrap<NativeGpuTextureView>(c.ResolveTarget).Handle,
                c.DepthSlice,
                c.LoadOp,
                c.StoreOp,
                c.ClearValue);
        }
    }

    public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var tsQs = 0UL;
        var tsBegin = QuerySetIndexUndefined;
        var tsEnd = QuerySetIndexUndefined;
        if (descriptor?.TimestampWrites is { } tw)
        {
            tsQs = GpuUnwrap.Unwrap<NativeGpuQuerySet>(tw.QuerySet).Handle;
            tsBegin = tw.BeginningOfPassWriteIndex ?? QuerySetIndexUndefined;
            tsEnd = tw.EndOfPassWriteIndex ?? QuerySetIndexUndefined;
        }
        var passH = icicle_wgpu_encoder_begin_compute_pass(Handle, label, tsQs, tsBegin, tsEnd);
        return new NativeGpuComputePassEncoder(passH, label);
    }

    public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size) =>
        icicle_wgpu_encoder_copy_buffer_to_buffer(
            Handle,
            GpuUnwrap.Unwrap<NativeGpuBuffer>(source).Handle,
            sourceOffset,
            GpuUnwrap.Unwrap<NativeGpuBuffer>(destination).Handle,
            destinationOffset,
            size);

    public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) =>
        icicle_wgpu_encoder_copy_buffer_to_texture(
            Handle,
            GpuUnwrap.Unwrap<NativeGpuBuffer>(source.Buffer).Handle,
            source.Offset,
            source.BytesPerRow ?? 0u,
            source.RowsPerImage ?? 0u,
            GpuUnwrap.Unwrap<NativeGpuTexture>(destination.Texture).Handle,
            destination.MipLevel,
            destination.Origin.X,
            destination.Origin.Y,
            destination.Origin.Z,
            destination.Aspect.ToWebGpuString(),
            copySize.Width,
            copySize.Height,
            copySize.DepthOrArrayLayers);

    public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize) =>
        icicle_wgpu_encoder_copy_texture_to_buffer(
            Handle,
            GpuUnwrap.Unwrap<NativeGpuTexture>(source.Texture).Handle,
            source.MipLevel,
            source.Origin.X,
            source.Origin.Y,
            source.Origin.Z,
            source.Aspect.ToWebGpuString(),
            GpuUnwrap.Unwrap<NativeGpuBuffer>(destination.Buffer).Handle,
            destination.Offset,
            destination.BytesPerRow ?? 0u,
            destination.RowsPerImage ?? 0u,
            copySize.Width,
            copySize.Height,
            copySize.DepthOrArrayLayers);

    public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize) =>
        icicle_wgpu_encoder_copy_texture_to_texture(
            Handle,
            GpuUnwrap.Unwrap<NativeGpuTexture>(source.Texture).Handle,
            source.MipLevel,
            source.Origin.X,
            source.Origin.Y,
            source.Origin.Z,
            source.Aspect.ToWebGpuString(),
            GpuUnwrap.Unwrap<NativeGpuTexture>(destination.Texture).Handle,
            destination.MipLevel,
            destination.Origin.X,
            destination.Origin.Y,
            destination.Origin.Z,
            destination.Aspect.ToWebGpuString(),
            copySize.Width,
            copySize.Height,
            copySize.DepthOrArrayLayers);

    public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
        icicle_wgpu_encoder_clear_buffer(
            Handle,
            GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle,
            offset,
            size ?? WholeSize);

    public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) =>
        icicle_wgpu_encoder_resolve_query_set(
            Handle,
            GpuUnwrap.Unwrap<NativeGpuQuerySet>(querySet).Handle,
            firstQuery,
            queryCount,
            GpuUnwrap.Unwrap<NativeGpuBuffer>(destination).Handle,
            destinationOffset);

    public void TransitionTextures(ReadOnlySpan<IGpuTexture> reads, ReadOnlySpan<IGpuTexture> writes)
    {
        var rBuf = reads.Length <= 16 ? stackalloc ulong[reads.Length] : new ulong[reads.Length];
        for (var i = 0; i < reads.Length; i++)
            rBuf[i] = GpuUnwrap.Unwrap<NativeGpuTexture>(reads[i]).Handle;
        var wBuf = writes.Length <= 16 ? stackalloc ulong[writes.Length] : new ulong[writes.Length];
        for (var i = 0; i < writes.Length; i++)
            wBuf[i] = GpuUnwrap.Unwrap<NativeGpuTexture>(writes[i]).Handle;
        fixed (ulong* rp = rBuf)
        fixed (ulong* wp = wBuf)
        {
            icicle_wgpu_encoder_transition_textures(
                Handle,
                (uint)reads.Length,
                reads.Length > 0 ? rp : null,
                (uint)writes.Length,
                writes.Length > 0 ? wp : null);
        }
    }

    public void PushDebugGroup(string groupLabel) => icicle_wgpu_encoder_push_debug_group(Handle, groupLabel);
    public void PopDebugGroup() => icicle_wgpu_encoder_pop_debug_group(Handle);
    public void InsertDebugMarker(string markerLabel) => icicle_wgpu_encoder_insert_debug_marker(Handle, markerLabel);

    public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var cb = icicle_wgpu_encoder_finish(Handle, label);
        return new NativeGpuCommandBuffer(cb, label);
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_encoder_release(h);
    }
}

public sealed unsafe class NativeGpuComputePassEncoder : IGpuComputePassEncoder
{
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuComputePassEncoder(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuComputePassEncoder() => ReleaseHandle();

    public void SetPipeline(IGpuComputePipeline pipeline) =>
        icicle_wgpu_compute_pass_set_pipeline(Handle, GpuUnwrap.Unwrap<NativeGpuComputePipeline>(pipeline).Handle);

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        var bgH = GpuUnwrap.Unwrap<NativeGpuBindGroup>(bindGroup).Handle;
        fixed (uint* p = dynamicOffsets)
            icicle_wgpu_compute_pass_set_bind_group(Handle, index, bgH, (uint)dynamicOffsets.Length, dynamicOffsets.Length > 0 ? p : null);
    }

    public void DispatchWorkgroups(uint workgroupCountX, uint workgroupCountY = 1, uint workgroupCountZ = 1) =>
        icicle_wgpu_compute_pass_dispatch(Handle, workgroupCountX, workgroupCountY, workgroupCountZ);

    public void DispatchWorkgroupsIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) =>
        icicle_wgpu_compute_pass_dispatch_indirect(Handle, GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle, indirectOffset);

    public void End() => icicle_wgpu_compute_pass_end(Handle);

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_compute_pass_release(h);
    }
}

public sealed unsafe class NativeGpuRenderPassEncoder : IGpuRenderPassEncoder
{
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuRenderPassEncoder(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuRenderPassEncoder() => ReleaseHandle();

    public void SetPipeline(IGpuRenderPipeline pipeline) =>
        icicle_wgpu_render_pass_set_pipeline(Handle, GpuUnwrap.Unwrap<NativeGpuRenderPipeline>(pipeline).Handle);

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        var bgH = GpuUnwrap.Unwrap<NativeGpuBindGroup>(bindGroup).Handle;
        fixed (uint* p = dynamicOffsets)
            icicle_wgpu_render_pass_set_bind_group(Handle, index, bgH, (uint)dynamicOffsets.Length, dynamicOffsets.Length > 0 ? p : null);
    }

    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
        icicle_wgpu_render_pass_set_vertex_buffer(Handle, slot, GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle, offset, size ?? WholeSize);

    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null) =>
        icicle_wgpu_render_pass_set_index_buffer(Handle, GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle, indexFormat.ToWebGpuString(), offset, size ?? WholeSize);

    public void SetViewport(float x, float y, float width, float height, float minDepth, float maxDepth) =>
        icicle_wgpu_render_pass_set_viewport(Handle, x, y, width, height, minDepth, maxDepth);

    public void SetScissorRect(uint x, uint y, uint width, uint height) =>
        icicle_wgpu_render_pass_set_scissor_rect(Handle, x, y, width, height);

    public void SetBlendConstant(GpuColor color) =>
        icicle_wgpu_render_pass_set_blend_constant(Handle, color.R, color.G, color.B, color.A);

    public void SetStencilReference(uint reference) =>
        icicle_wgpu_render_pass_set_stencil_reference(Handle, reference);

    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0) =>
        icicle_wgpu_render_pass_draw(Handle, vertexCount, instanceCount, firstVertex, firstInstance);

    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0) =>
        icicle_wgpu_render_pass_draw_indexed(Handle, indexCount, instanceCount, firstIndex, baseVertex, firstInstance);

    public void DrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) =>
        icicle_wgpu_render_pass_draw_indirect(Handle, GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle, indirectOffset);

    public void DrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset) =>
        icicle_wgpu_render_pass_draw_indexed_indirect(Handle, GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle, indirectOffset);

    public void MultiDrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0) =>
        icicle_wgpu_render_pass_multi_draw_indirect(
            Handle,
            GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle,
            indirectOffset,
            maxDrawCount,
            drawCountBuffer is null ? 0UL : GpuUnwrap.Unwrap<NativeGpuBuffer>(drawCountBuffer).Handle,
            drawCountBufferOffset);

    public void MultiDrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0) =>
        icicle_wgpu_render_pass_multi_draw_indexed_indirect(
            Handle,
            GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle,
            indirectOffset,
            maxDrawCount,
            drawCountBuffer is null ? 0UL : GpuUnwrap.Unwrap<NativeGpuBuffer>(drawCountBuffer).Handle,
            drawCountBufferOffset);

    public void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> bundles)
    {
        if (bundles.IsEmpty) return;
        var buf = bundles.Length <= 16 ? stackalloc ulong[bundles.Length] : new ulong[bundles.Length];
        for (var i = 0; i < bundles.Length; i++)
            buf[i] = GpuUnwrap.Unwrap<NativeGpuRenderBundle>(bundles[i]).Handle;
        fixed (ulong* p = buf)
            icicle_wgpu_render_pass_execute_bundles(Handle, (uint)bundles.Length, p);
    }

    public void BeginOcclusionQuery(uint queryIndex) => icicle_wgpu_render_pass_begin_occlusion_query(Handle, queryIndex);
    public void EndOcclusionQuery() => icicle_wgpu_render_pass_end_occlusion_query(Handle);
    public void End() => icicle_wgpu_render_pass_end(Handle);

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_render_pass_release(h);
    }
}

public sealed unsafe class NativeGpuRenderBundleEncoder : IGpuRenderBundleEncoder
{
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuRenderBundleEncoder(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuRenderBundleEncoder() => ReleaseHandle();

    public void SetPipeline(IGpuRenderPipeline pipeline) =>
        icicle_wgpu_rbe_set_pipeline(Handle, GpuUnwrap.Unwrap<NativeGpuRenderPipeline>(pipeline).Handle);

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        var bgH = GpuUnwrap.Unwrap<NativeGpuBindGroup>(bindGroup).Handle;
        fixed (uint* p = dynamicOffsets)
            icicle_wgpu_rbe_set_bind_group(Handle, index, bgH, (uint)dynamicOffsets.Length, dynamicOffsets.Length > 0 ? p : null);
    }

    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
        icicle_wgpu_rbe_set_vertex_buffer(Handle, slot, GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle, offset, size ?? WholeSize);

    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null) =>
        icicle_wgpu_rbe_set_index_buffer(Handle, GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle, indexFormat.ToWebGpuString(), offset, size ?? WholeSize);

    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0) =>
        icicle_wgpu_rbe_draw(Handle, vertexCount, instanceCount, firstVertex, firstInstance);

    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0) =>
        icicle_wgpu_rbe_draw_indexed(Handle, indexCount, instanceCount, firstIndex, baseVertex, firstInstance);

    public IGpuRenderBundle Finish(GpuRenderBundleDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        return new NativeGpuRenderBundle(icicle_wgpu_rbe_finish(Handle, label), label);
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_rbe_release(h);
    }
}

public sealed class NativeGpuRenderBundle : IGpuRenderBundle
{
    private ulong _handle;
    public string Label { get; set; }
    internal ulong Handle => Volatile.Read(ref _handle);

    internal NativeGpuRenderBundle(ulong handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuRenderBundle() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) icicle_wgpu_rb_release(h);
    }
}

public sealed class NativeCanvasContext : IGpuCanvasContext
{
    private readonly List<NativeGpuTextureView> _frameViews = [];
    private ulong _handle;
    private NativeGpuDevice? _device;
    private GpuCanvasConfiguration? _config;
    private NativeGpuTexture? _currentTexture;

    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public GpuTextureFormat Format { get; private set; }
    public GpuTextureUsage Usage { get; private set; }

    internal NativeCanvasContext(ulong handle)
    {
        _handle = handle;
    }

    ~NativeCanvasContext() => ReleaseHandle();

    public void Configure(GpuCanvasConfiguration configuration)
    {
        ReleaseCurrentFrame();
        var h = Volatile.Read(ref _handle);
        if (h == 0)
            throw new ObjectDisposedException(nameof(NativeCanvasContext));

        var dev = GpuUnwrap.Unwrap<NativeGpuDevice>(configuration.Device);
        var ok = icicle_wgpu_surface_configure(
            h,
            dev.Handle,
            dev.StateHandle,
            configuration.Format.ToWebGpuString(),
            (ulong)configuration.Usage,
            configuration.Width,
            configuration.Height,
            configuration.PresentMode.ToWebGpuString(),
            NativeJson.WriteViewFormats(configuration.ViewFormats));
        if (ok == 0)
        {
            var err = ReadTlsString(icicle_wgpu_last_error());
            throw new GpuException(string.IsNullOrEmpty(err) ? "surface.configure failed" : err);
        }

        _device = dev;
        Width = configuration.Width;
        Height = configuration.Height;
        Format = configuration.Format;
        Usage = configuration.Usage;
        _config = configuration with
        {
            ViewFormats = configuration.ViewFormats is { } vf ? [.. vf] : [],
        };
    }

    public void Unconfigure()
    {
        ReleaseCurrentFrame();
        var h = Volatile.Read(ref _handle);
        if (h != 0)
            icicle_wgpu_surface_unconfigure(h);
        _config = null;
        _device = null;
    }

    public GpuCanvasConfiguration? GetConfiguration() => _config;

    public IGpuTexture GetCurrentTexture()
    {
        if (_device is null)
            throw new InvalidOperationException("getCurrentTexture: context is not configured");
        var h = Volatile.Read(ref _handle);
        var ptr = icicle_wgpu_surface_get_current_texture(h);
        if (ptr == 0)
        {
            var err = ReadTlsString(icicle_wgpu_last_error());
            throw new GpuException(string.IsNullOrEmpty(err) ? "getCurrentTexture failed" : err);
        }
        var info = NativeJson.ParseSurfaceTexture(ReadTlsString(ptr));
        var tex = new NativeGpuTexture(
            info.Handle,
            new GpuTextureDescriptor
            {
                Label = "surface-current-texture",
                Size = new GpuExtent3D(info.Width, info.Height, 1),
                Format = info.Format,
                Usage = info.Usage,
            },
            owned: false,
            ephemeralViews: _frameViews);
        _currentTexture = tex;
        return tex;
    }

    public void Present()
    {
        var h = Volatile.Read(ref _handle);
        if (h != 0)
            icicle_wgpu_surface_present(h);
        ReleaseCurrentFrame();
    }

    public void Dispose()
    {
        ReleaseCurrentFrame();
        ReleaseHandle();
        _config = null;
        _device = null;
        GC.SuppressFinalize(this);
    }

    private void ReleaseCurrentFrame()
    {
        _currentTexture?.DetachSwapchain();
        _currentTexture = null;
        for (var i = 0; i < _frameViews.Count; i++)
            _frameViews[i].DisposeOwned();
        _frameViews.Clear();
    }

    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
            icicle_wgpu_surface_destroy(h);
    }
}
