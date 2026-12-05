using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks.Sources;
using Icicle.Gpu;
using static Icicle.WebGpu.Native.NativeBindings;
using static Icicle.WebGpu.Native.WgpuEnums;

namespace Icicle.WebGpu.Native;

public static class NativeWebGpu
{
    /// <summary>Creates a native WebGPU entry backed by wgpu-native (Vulkan).</summary>
    public static INativeGpu CreateNativeGpu(GpuAdapterPreference adapter = GpuAdapterPreference.Hardware) =>
        new NativeGpu(adapter == GpuAdapterPreference.Software);
}

internal unsafe ref struct Utf8Text
{
    private byte[]? _rented;
    public readonly ReadOnlySpan<byte> Bytes;
    public readonly bool IsEmpty;

    public Utf8Text(string? value, Span<byte> stackBuf)
    {
        if (string.IsNullOrEmpty(value))
        {
            _rented = null;
            Bytes = default;
            IsEmpty = true;
            return;
        }
        IsEmpty = false;
        var max = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (max <= stackBuf.Length)
        {
            _rented = null;
            Bytes = stackBuf[..Encoding.UTF8.GetBytes(value, stackBuf)];
            return;
        }
        var exact = Encoding.UTF8.GetByteCount(value);
        if (exact <= stackBuf.Length)
        {
            _rented = null;
            Bytes = stackBuf[..Encoding.UTF8.GetBytes(value, stackBuf)];
        }
        else
        {
            _rented = ArrayPool<byte>.Shared.Rent(exact);
            Bytes = _rented.AsSpan(0, Encoding.UTF8.GetBytes(value, _rented));
        }
    }

    public readonly WgpuStringView AsView(byte* pinned, bool nullIfEmpty = false) =>
        IsEmpty ? (nullIfEmpty ? WgpuStringView.Undefined : default) : new WgpuStringView(pinned, (nuint)Bytes.Length);

    public void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<byte>.Shared.Return(_rented);
            _rented = null;
        }
    }
}

internal readonly record struct AsyncOpResult(bool Ok, uint Status, uint ErrorType, string Message, bool Aborted = false);

internal sealed class AsyncOpBoxPool
{
    private const int MaxPooled = 64;
    private readonly Lock _lock = new();
    private readonly Stack<AsyncOpBox> _pool = new();
    private bool _disposed;

    public AsyncOpBox Rent()
    {
        lock (_lock)
        {
            if (_pool.Count > 0)
                return _pool.Pop();
        }
        return new AsyncOpBox(this);
    }

    public void Return(AsyncOpBox box)
    {
        lock (_lock)
        {
            if (!_disposed && _pool.Count < MaxPooled)
            {
                box.ResetForReuse();
                _pool.Push(box);
                return;
            }
        }
        box.FreeHandle();
    }

    public void Dispose()
    {
        AsyncOpBox[] toFree;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            toFree = [.. _pool];
            _pool.Clear();
        }
        for (var i = 0; i < toFree.Length; i++)
            toFree[i].FreeHandle();
    }
}

internal sealed class AsyncOpBox
{
    private const int CallbackBit = 1;
    private const int ConsumerBit = 2;

    private readonly AsyncOpBoxPool _pool;
    private GCHandle _selfHandle;
    private int _refState;
    private AsyncOpResult _result;

    public nint HandlePtr { get; }
    public bool IsDone => (Volatile.Read(ref _refState) & CallbackBit) != 0;

    public AsyncOpBox(AsyncOpBoxPool pool)
    {
        _pool = pool;
        _selfHandle = GCHandle.Alloc(this);
        HandlePtr = GCHandle.ToIntPtr(_selfHandle);
    }

    public void CompleteFromCallback(in AsyncOpResult result)
    {
        _result = result;
        if ((Interlocked.Or(ref _refState, CallbackBit) & ConsumerBit) != 0)
            _pool.Return(this);
    }

    public AsyncOpResult Consume()
    {
        var result = _result;
        if ((Interlocked.Or(ref _refState, ConsumerBit) & CallbackBit) != 0)
            _pool.Return(this);
        return result;
    }

    public void Abandon()
    {
        if ((Interlocked.Or(ref _refState, ConsumerBit) & CallbackBit) != 0)
            _pool.Return(this);
    }

    public void ResetForReuse()
    {
        _result = default;
        Volatile.Write(ref _refState, 0);
    }

    public void FreeHandle()
    {
        if (_selfHandle.IsAllocated)
            _selfHandle.Free();
    }
}

internal sealed class DeviceCallbackState
{
    private readonly Lock _sync = new();
    private List<GpuError>? _errors;
    private int _pendingFlags;
    private bool _lost;
    private uint _lostReason;
    private string _lostMessage = string.Empty;

    public bool HasPending => Volatile.Read(ref _pendingFlags) != 0;

    public void RecordError(uint errorType, string message)
    {
        lock (_sync)
        {
            _errors ??= [];
            _errors.Add(new GpuError(FromErrorType(errorType), message));
            Interlocked.Or(ref _pendingFlags, 1);
        }
    }

    public void RecordLost(uint reason, string message, bool signalPending = true)
    {
        lock (_sync)
        {
            if (!_lost)
            {
                _lost = true;
                _lostReason = reason;
                _lostMessage = message;
                if (signalPending)
                    Interlocked.Or(ref _pendingFlags, 2);
            }
        }
    }

    public void Drain(bool wantLost, out List<GpuError>? errors, out GpuDeviceLostInfo? lostInfo)
    {
        errors = null;
        lostInfo = null;
        var mask = wantLost ? 3 : 1;
        if ((Volatile.Read(ref _pendingFlags) & mask) == 0)
            return;

        lock (_sync)
        {
            var flags = Interlocked.And(ref _pendingFlags, ~mask);
            if ((flags & 1) != 0 && _errors is { Count: > 0 })
            {
                errors = _errors;
                _errors = null;
            }
            if (wantLost && (flags & 2) != 0 && _lost)
            {
                var reason = _lostReason == WgpuDeviceLostReason.Destroyed
                    ? GpuDeviceLostReason.Destroyed
                    : GpuDeviceLostReason.Unknown;
                lostInfo = new GpuDeviceLostInfo(reason, _lostMessage);
            }
        }
    }
}

internal static unsafe class WgpuCallbacks
{
    internal sealed class RequestDeviceBox
    {
        public uint Status;
        public nint Device;
        public string Message = string.Empty;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnRequestDevice(uint status, nint device, WgpuStringView message, void* userdata1, void* userdata2)
    {
        if (userdata1 is null) return;
        try
        {
            if (GCHandle.FromIntPtr((nint)userdata1).Target is RequestDeviceBox box)
            {
                box.Status = status;
                box.Device = device;
                box.Message = message.ToManagedString();
            }
        }
        catch
        {
            // Never unwind managed exceptions into native frames.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnDeviceLost(nint* device, uint reason, WgpuStringView message, void* userdata1, void* userdata2)
    {
        if (userdata1 is null) return;
        try
        {
            if (GCHandle.FromIntPtr((nint)userdata1).Target is DeviceCallbackState st)
                st.RecordLost(reason, message.ToManagedString());
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnUncapturedError(nint* device, uint errorType, WgpuStringView message, void* userdata1, void* userdata2)
    {
        if (userdata1 is null) return;
        try
        {
            if (GCHandle.FromIntPtr((nint)userdata1).Target is DeviceCallbackState st)
                st.RecordError(errorType, message.ToManagedString());
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnPopErrorScope(uint status, uint errorType, WgpuStringView message, void* userdata1, void* userdata2)
    {
        if (userdata1 is null) return;
        try
        {
            if (GCHandle.FromIntPtr((nint)userdata1).Target is AsyncOpBox box)
            {
                var ok = status == WgpuStatus.Success;
                var msg = errorType <= WgpuErrorType.NoError && ok ? string.Empty : message.ToManagedString();
                box.CompleteFromCallback(new AsyncOpResult(ok, status, errorType, msg));
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnBufferMap(uint status, WgpuStringView message, void* userdata1, void* userdata2)
    {
        if (userdata1 is null) return;
        try
        {
            if (GCHandle.FromIntPtr((nint)userdata1).Target is AsyncOpBox box)
            {
                var ok = status == WgpuMapAsyncStatus.Success;
                var aborted = status is WgpuMapAsyncStatus.Aborted or WgpuMapAsyncStatus.CallbackCancelled;
                var msg = ok ? string.Empty : message.ToManagedString();
                box.CompleteFromCallback(new AsyncOpResult(ok, status, 0, msg, aborted));
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnQueueWorkDone(uint status, WgpuStringView message, void* userdata1, void* userdata2)
    {
        if (userdata1 is null) return;
        try
        {
            if (GCHandle.FromIntPtr((nint)userdata1).Target is AsyncOpBox box)
            {
                var ok = status == WgpuStatus.Success;
                var msg = ok ? string.Empty : message.ToManagedString();
                box.CompleteFromCallback(new AsyncOpResult(ok, status, 0, msg));
            }
        }
        catch
        {
        }
    }

    public static GpuAdapterInfo ReadAdapterInfo(in WgpuAdapterInfo info)
    {
        var rawDev = info.Device.ToManagedString();
        var rawDesc = info.Description.ToManagedString();
        var fullDesc = rawDesc.Length == 0 ? rawDev : string.Concat(rawDev, ": ", rawDesc);
        return new GpuAdapterInfo
        {
            Vendor = NormalizeIdentifier(info.Vendor.ToManagedString()),
            Architecture = NormalizeIdentifier(info.Architecture.ToManagedString()),
            Device = NormalizeIdentifier(rawDev),
            Description = fullDesc,
            SubgroupMinSize = info.SubgroupMinSize,
            SubgroupMaxSize = info.SubgroupMaxSize,
            IsFallbackAdapter = info.AdapterType == WgpuAdapterType.Cpu,
        };
    }

    public static HashSet<string> ReadFeatures(in WgpuSupportedFeatures feats)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var count = checked((int)feats.FeatureCount);
        for (var i = 0; i < count; i++)
        {
            if (FeatureToString(feats.Features[i]) is { } name)
                set.Add(name);
        }
        return set;
    }
}

public sealed unsafe class NativeGpu : INativeGpu
{
    private readonly bool _defaultForceFallback;
    private nint _instance;

    internal NativeGpu(bool forceFallback)
    {
        _defaultForceFallback = forceFallback;
        WgpuInstanceExtras extras = default;
        extras.Chain.SType = WgpuSType.InstanceExtras;
        extras.Backends = WgpuInstanceBackend.Vulkan;
        extras.Flags = WgpuInstanceFlag.ValidationIndirectCall | WgpuInstanceFlag.DiscardHalLabels;
        WgpuInstanceDescriptor desc = default;
        desc.NextInChain = &extras.Chain;
        _instance = wgpuCreateInstance(&desc);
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
        var powerPref = options?.PowerPreference ?? GpuPowerPreference.Default;

        var enumOpts = new WgpuInstanceEnumerateAdapterOptions { Backends = WgpuInstanceBackend.Vulkan };
        var count = checked((int)wgpuInstanceEnumerateAdapters(inst, &enumOpts, null));
        if (count == 0)
            return Task.FromResult<IGpuAdapter?>(null);

        Span<nint> raw = count <= 16 ? stackalloc nint[count] : new nint[count];
        fixed (nint* p = raw)
            wgpuInstanceEnumerateAdapters(inst, &enumOpts, p);

        nint chosen = 0;
        var bestRank = -1;
        for (var i = 0; i < count; i++)
        {
            var a = raw[i];
            var probe = WgpuAdapterInfo.Create();
            wgpuAdapterGetInfo(a, &probe);
            var rank = RankAdapter(probe.AdapterType, forceFallback, powerPref);
            wgpuAdapterInfoFreeMembers(probe);
            if (rank > bestRank)
            {
                if (chosen != 0) wgpuAdapterRelease(chosen);
                chosen = a;
                bestRank = rank;
            }
            else
            {
                wgpuAdapterRelease(a);
            }
        }
        if (chosen == 0)
            return Task.FromResult<IGpuAdapter?>(null);

        var info = WgpuAdapterInfo.Create();
        wgpuAdapterGetInfo(chosen, &info);
        WgpuSupportedFeatures feats = default;
        wgpuAdapterGetFeatures(chosen, &feats);
        var limits = WgpuLimits.CreateUndefined();
        wgpuAdapterGetLimits(chosen, &limits);
        try
        {
            return Task.FromResult<IGpuAdapter?>(new NativeGpuAdapter(
                chosen,
                WgpuCallbacks.ReadAdapterInfo(info),
                WgpuCallbacks.ReadFeatures(feats),
                limits.ToGpuLimits()));
        }
        finally
        {
            wgpuAdapterInfoFreeMembers(info);
            wgpuSupportedFeaturesFreeMembers(feats);
        }
    }

    private static int RankAdapter(uint adapterType, bool forceFallback, GpuPowerPreference powerPref)
    {
        if (forceFallback)
            return adapterType == WgpuAdapterType.Cpu ? 100 : -1;
        if (powerPref == GpuPowerPreference.LowPower)
        {
            return adapterType switch
            {
                WgpuAdapterType.IntegratedGpu => 30,
                WgpuAdapterType.DiscreteGpu => 20,
                WgpuAdapterType.Unknown => 10,
                _ => 1,
            };
        }
        return adapterType switch
        {
            WgpuAdapterType.DiscreteGpu => 30,
            WgpuAdapterType.IntegratedGpu => 20,
            WgpuAdapterType.Unknown => 10,
            _ => 1,
        };
    }

    public GpuTextureFormat GetPreferredCanvasFormat() => GpuTextureFormat.Bgra8Unorm;

    public IGpuCanvasContext CreateCanvasContext(NativeWindowHandle window)
    {
        var inst = Volatile.Read(ref _instance);
        if (inst == 0)
            throw new ObjectDisposedException(nameof(NativeGpu));

        var desc = new WgpuSurfaceDescriptor { Label = WgpuStringView.Undefined };
        nint surface;
        if (OperatingSystem.IsWindows())
        {
            if (!string.Equals(window.Kind, "win32", StringComparison.Ordinal) ||
                !TryParseNonZeroHex(window.WindowHandle, out var hwnd))
            {
                throw new GpuException("createCanvasContext: expected a win32 window with a non-zero hex handle");
            }
            var src = new WgpuSurfaceSourceWindowsHwnd
            {
                Chain = new WgpuChainedStruct { SType = WgpuSType.SurfaceSourceWindowsHwnd },
                Hinstance = GetModuleHandleW(0),
                Hwnd = (nint)hwnd,
            };
            desc.NextInChain = &src.Chain;
            surface = wgpuInstanceCreateSurface(inst, &desc);
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (window.Kind is not ("metal" or "cocoa") ||
                !TryParseNonZeroHex(window.WindowHandle, out var layer))
            {
                throw new GpuException("createCanvasContext: expected a metal layer with a non-zero hex handle");
            }
            var src = new WgpuSurfaceSourceMetalLayer
            {
                Chain = new WgpuChainedStruct { SType = WgpuSType.SurfaceSourceMetalLayer },
                Layer = (nint)layer,
            };
            desc.NextInChain = &src.Chain;
            surface = wgpuInstanceCreateSurface(inst, &desc);
        }
        else if (string.Equals(window.Kind, "wayland", StringComparison.Ordinal))
        {
            if (!TryParseNonZeroHex(window.DisplayHandle, out var display) ||
                !TryParseNonZeroHex(window.WindowHandle, out var wlSurface))
            {
                throw new GpuException("createCanvasContext: expected a wayland window with non-zero hex handles");
            }
            var src = new WgpuSurfaceSourceWaylandSurface
            {
                Chain = new WgpuChainedStruct { SType = WgpuSType.SurfaceSourceWaylandSurface },
                Display = (nint)display,
                Surface = (nint)wlSurface,
            };
            desc.NextInChain = &src.Chain;
            surface = wgpuInstanceCreateSurface(inst, &desc);
        }
        else
        {
            if (!string.Equals(window.Kind, "x11", StringComparison.Ordinal) ||
                !TryParseNonZeroHex(window.DisplayHandle, out var display) ||
                !TryParseNonZeroHex(window.WindowHandle, out var xwindow))
            {
                throw new GpuException("createCanvasContext: expected an x11 window with non-zero hex handles");
            }
            var src = new WgpuSurfaceSourceXlibWindow
            {
                Chain = new WgpuChainedStruct { SType = WgpuSType.SurfaceSourceXlibWindow },
                Display = (nint)display,
                Window = xwindow,
            };
            desc.NextInChain = &src.Chain;
            surface = wgpuInstanceCreateSurface(inst, &desc);
        }

        if (surface == 0)
            throw new GpuException("createCanvasContext: failed to create Vulkan surface");
        return new NativeCanvasContext(surface);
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
            wgpuInstanceRelease(h);
    }
}

public sealed unsafe class NativeGpuAdapter : IGpuAdapter
{
    private nint _handle;

    public IReadOnlySet<string> Features { get; }
    public GpuLimits Limits { get; }
    public GpuAdapterInfo Info { get; }

    internal NativeGpuAdapter(nint handle, GpuAdapterInfo info, HashSet<string> features, GpuLimits limits)
    {
        _handle = handle;
        Info = info;
        Features = features;
        Limits = limits;
    }

    ~NativeGpuAdapter() => ReleaseHandle();

    public Task<IGpuDevice> RequestDeviceAsync(GpuDeviceDescriptor? descriptor = null)
    {
        var adapter = Volatile.Read(ref _handle);
        if (adapter == 0)
            throw new ObjectDisposedException(nameof(NativeGpuAdapter));

        uint[]? reqFeatures = null;
        if (descriptor?.RequiredFeatures is { Count: > 0 } rf)
        {
            reqFeatures = new uint[rf.Count];
            for (var i = 0; i < rf.Count; i++)
            {
                var name = rf[i];
                if (!TryParseFeature(name, out var feat) || wgpuAdapterHasFeature(adapter, feat) == 0)
                    throw new ArgumentException($"Unsupported feature: {name}");
                reqFeatures[i] = feat;
            }
        }

        var limits = WgpuLimits.CreateUndefined();
        var anyLimit = false;
        if (descriptor?.RequiredLimits is { Count: > 0 } rl)
        {
            var adapterLimits = WgpuLimits.CreateUndefined();
            wgpuAdapterGetLimits(adapter, &adapterLimits);
            anyLimit = ApplyRequiredLimits(rl, in adapterLimits, ref limits);
        }

        var cbState = new DeviceCallbackState();
        var cbHandle = GCHandle.Alloc(cbState);
        var adapterRetained = false;
        nint devHandle = 0;
        nint queue = 0;
        WgpuSupportedFeatures devFeats = default;
        var info = WgpuAdapterInfo.Create();
        var hasFeats = false;
        var hasInfo = false;
        var transferred = false;
        try
        {
            // Retain the adapter for the lifetime of the device so surface reconfiguration after GC is safe.
            wgpuAdapterAddRef(adapter);
            adapterRetained = true;

            var reqBox = new WgpuCallbacks.RequestDeviceBox();
            var reqHandle = GCHandle.Alloc(reqBox);
            try
            {
                using var labelText = new Utf8Text(descriptor?.Label, stackalloc byte[128]);
                fixed (byte* labelPtr = labelText.Bytes)
                fixed (uint* featPtr = reqFeatures)
                {
                    var desc = new WgpuDeviceDescriptor
                    {
                        Label = labelText.AsView(labelPtr),
                        RequiredFeatureCount = (nuint)(reqFeatures?.Length ?? 0),
                        RequiredFeatures = featPtr,
                        RequiredLimits = anyLimit ? &limits : null,
                        DefaultQueue = new WgpuQueueDescriptor { Label = WgpuStringView.Undefined },
                        DeviceLostCallbackInfo = new WgpuDeviceLostCallbackInfo
                        {
                            Mode = WgpuCallbackMode.AllowSpontaneous,
                            Callback = &WgpuCallbacks.OnDeviceLost,
                            Userdata1 = (void*)GCHandle.ToIntPtr(cbHandle),
                        },
                        UncapturedErrorCallbackInfo = new WgpuUncapturedErrorCallbackInfo
                        {
                            Callback = &WgpuCallbacks.OnUncapturedError,
                            Userdata1 = (void*)GCHandle.ToIntPtr(cbHandle),
                        },
                    };
                    var cbInfo = new WgpuRequestDeviceCallbackInfo
                    {
                        Mode = WgpuCallbackMode.AllowSpontaneous,
                        Callback = &WgpuCallbacks.OnRequestDevice,
                        Userdata1 = (void*)GCHandle.ToIntPtr(reqHandle),
                    };
                    wgpuAdapterRequestDevice(adapter, &desc, cbInfo);
                }
            }
            finally
            {
                reqHandle.Free();
            }

            devHandle = reqBox.Device;
            if (reqBox.Status != WgpuStatus.Success || devHandle == 0)
                throw new GpuException(string.IsNullOrEmpty(reqBox.Message) ? "requestDevice failed" : reqBox.Message);

            queue = wgpuDeviceGetQueue(devHandle);
            if (queue == 0)
                throw new GpuException("requestDevice failed to acquire default queue");
            var tsPeriod = wgpuQueueGetTimestampPeriod(queue);
            wgpuDeviceGetFeatures(devHandle, &devFeats);
            hasFeats = true;
            var devLimits = WgpuLimits.CreateUndefined();
            wgpuDeviceGetLimits(devHandle, &devLimits);
            wgpuAdapterGetInfo(adapter, &info);
            hasInfo = true;

            var device = new NativeGpuDevice(
                devHandle,
                adapter,
                cbState,
                cbHandle,
                queue,
                tsPeriod,
                WgpuCallbacks.ReadFeatures(devFeats),
                devLimits.ToGpuLimits(),
                WgpuCallbacks.ReadAdapterInfo(info),
                descriptor?.Label ?? string.Empty);
            transferred = true;
            return Task.FromResult<IGpuDevice>(device);
        }
        finally
        {
            if (hasFeats) wgpuSupportedFeaturesFreeMembers(devFeats);
            if (hasInfo) wgpuAdapterInfoFreeMembers(info);
            if (!transferred)
            {
                if (queue != 0) wgpuQueueRelease(queue);
                if (devHandle != 0) wgpuDeviceRelease(devHandle);
                if (cbHandle.IsAllocated) cbHandle.Free();
                if (adapterRetained) wgpuAdapterRelease(adapter);
            }
        }
    }

    private static bool ApplyRequiredLimits(
        IReadOnlyDictionary<string, ulong> requested,
        in WgpuLimits supported,
        ref WgpuLimits dst)
    {
        var any = false;
        foreach (var (k, v) in requested)
        {
            any = true;
            switch (k)
            {
                case "maxTextureDimension1D": CheckU32(k, v, supported.MaxTextureDimension1D, ref dst.MaxTextureDimension1D); break;
                case "maxTextureDimension2D": CheckU32(k, v, supported.MaxTextureDimension2D, ref dst.MaxTextureDimension2D); break;
                case "maxTextureDimension3D": CheckU32(k, v, supported.MaxTextureDimension3D, ref dst.MaxTextureDimension3D); break;
                case "maxTextureArrayLayers": CheckU32(k, v, supported.MaxTextureArrayLayers, ref dst.MaxTextureArrayLayers); break;
                case "maxBindGroups": CheckU32(k, v, supported.MaxBindGroups, ref dst.MaxBindGroups); break;
                case "maxBindGroupsPlusVertexBuffers": CheckU32(k, v, supported.MaxBindGroupsPlusVertexBuffers, ref dst.MaxBindGroupsPlusVertexBuffers); break;
                case "maxBindingsPerBindGroup": CheckU32(k, v, supported.MaxBindingsPerBindGroup, ref dst.MaxBindingsPerBindGroup); break;
                case "maxDynamicUniformBuffersPerPipelineLayout": CheckU32(k, v, supported.MaxDynamicUniformBuffersPerPipelineLayout, ref dst.MaxDynamicUniformBuffersPerPipelineLayout); break;
                case "maxDynamicStorageBuffersPerPipelineLayout": CheckU32(k, v, supported.MaxDynamicStorageBuffersPerPipelineLayout, ref dst.MaxDynamicStorageBuffersPerPipelineLayout); break;
                case "maxSampledTexturesPerShaderStage": CheckU32(k, v, supported.MaxSampledTexturesPerShaderStage, ref dst.MaxSampledTexturesPerShaderStage); break;
                case "maxSamplersPerShaderStage": CheckU32(k, v, supported.MaxSamplersPerShaderStage, ref dst.MaxSamplersPerShaderStage); break;
                case "maxStorageBuffersPerShaderStage":
                case "maxStorageBuffersInVertexStage":
                case "maxStorageBuffersInFragmentStage":
                    CheckStageU32(k, v, supported.MaxStorageBuffersPerShaderStage, ref dst.MaxStorageBuffersPerShaderStage);
                    break;
                case "maxStorageTexturesPerShaderStage":
                case "maxStorageTexturesInVertexStage":
                case "maxStorageTexturesInFragmentStage":
                    CheckStageU32(k, v, supported.MaxStorageTexturesPerShaderStage, ref dst.MaxStorageTexturesPerShaderStage);
                    break;
                case "maxUniformBuffersPerShaderStage": CheckU32(k, v, supported.MaxUniformBuffersPerShaderStage, ref dst.MaxUniformBuffersPerShaderStage); break;
                case "maxUniformBufferBindingSize": CheckU64(k, v, supported.MaxUniformBufferBindingSize, ref dst.MaxUniformBufferBindingSize); break;
                case "maxStorageBufferBindingSize": CheckU64(k, v, supported.MaxStorageBufferBindingSize, ref dst.MaxStorageBufferBindingSize); break;
                case "minUniformBufferOffsetAlignment": CheckMinU32(k, v, supported.MinUniformBufferOffsetAlignment, ref dst.MinUniformBufferOffsetAlignment); break;
                case "minStorageBufferOffsetAlignment": CheckMinU32(k, v, supported.MinStorageBufferOffsetAlignment, ref dst.MinStorageBufferOffsetAlignment); break;
                case "maxVertexBuffers": CheckU32(k, v, supported.MaxVertexBuffers, ref dst.MaxVertexBuffers); break;
                case "maxBufferSize": CheckU64(k, v, supported.MaxBufferSize, ref dst.MaxBufferSize); break;
                case "maxVertexAttributes": CheckU32(k, v, supported.MaxVertexAttributes, ref dst.MaxVertexAttributes); break;
                case "maxVertexBufferArrayStride": CheckU32(k, v, supported.MaxVertexBufferArrayStride, ref dst.MaxVertexBufferArrayStride); break;
                case "maxInterStageShaderVariables": CheckU32(k, v, supported.MaxInterStageShaderVariables, ref dst.MaxInterStageShaderVariables); break;
                case "maxColorAttachments": CheckU32(k, v, supported.MaxColorAttachments, ref dst.MaxColorAttachments); break;
                case "maxColorAttachmentBytesPerSample": CheckU32(k, v, supported.MaxColorAttachmentBytesPerSample, ref dst.MaxColorAttachmentBytesPerSample); break;
                case "maxComputeWorkgroupStorageSize": CheckU32(k, v, supported.MaxComputeWorkgroupStorageSize, ref dst.MaxComputeWorkgroupStorageSize); break;
                case "maxComputeInvocationsPerWorkgroup": CheckU32(k, v, supported.MaxComputeInvocationsPerWorkgroup, ref dst.MaxComputeInvocationsPerWorkgroup); break;
                case "maxComputeWorkgroupSizeX": CheckU32(k, v, supported.MaxComputeWorkgroupSizeX, ref dst.MaxComputeWorkgroupSizeX); break;
                case "maxComputeWorkgroupSizeY": CheckU32(k, v, supported.MaxComputeWorkgroupSizeY, ref dst.MaxComputeWorkgroupSizeY); break;
                case "maxComputeWorkgroupSizeZ": CheckU32(k, v, supported.MaxComputeWorkgroupSizeZ, ref dst.MaxComputeWorkgroupSizeZ); break;
                case "maxComputeWorkgroupsPerDimension": CheckU32(k, v, supported.MaxComputeWorkgroupsPerDimension, ref dst.MaxComputeWorkgroupsPerDimension); break;
                default:
                    throw new GpuException($"Unknown limit \"{k}\"");
            }
        }
        return any;

        static void CheckU32(string name, ulong v, uint maxSupported, ref uint target)
        {
            if (v > uint.MaxValue - 1UL || (uint)v > maxSupported)
                throw new GpuException($"Limit \"{name}\" out of range.");
            target = (uint)v;
        }

        static void CheckMinU32(string name, ulong v, uint minSupported, ref uint target)
        {
            if (v > uint.MaxValue - 1UL || (uint)v < minSupported)
                throw new GpuException($"Limit \"{name}\" out of range.");
            target = (uint)v;
        }

        static void CheckU64(string name, ulong v, ulong maxSupported, ref ulong target)
        {
            if (v > maxSupported)
                throw new GpuException($"Limit \"{name}\" out of range.");
            target = v;
        }

        static void CheckStageU32(string name, ulong v, uint maxSupported, ref uint target)
        {
            if (v > uint.MaxValue - 1UL || (uint)v > maxSupported)
                throw new GpuException($"Limit \"{name}\" out of range.");
            var u32 = (uint)v;
            target = target == WgpuConst.LimitU32Undefined ? u32 : Math.Max(target, u32);
        }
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
            wgpuAdapterRelease(h);
    }
}

public sealed class NativeGpuDevice : INativeGpuDevice
{
    private const int MaxPooledWaiters = 64;

    private static readonly AsyncOpResult OkResult = new(true, 0, WgpuErrorType.NoError, string.Empty);
    private static readonly AsyncOpResult DestroyedResult = new(false, 0, 0, "Device destroyed", Aborted: true);

    private sealed class AsyncOpWaiter(NativeGpuDevice owner) : IValueTaskSource<AsyncOpResult>
    {
        private ManualResetValueTaskSourceCore<AsyncOpResult> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public AsyncOpBox? Box;
        public Action? OnAbort;
        public bool ResolveOnDestroy;

        public ValueTask<AsyncOpResult> Arm(AsyncOpBox box, Action? onAbort, bool resolveOnDestroy)
        {
            Box = box;
            OnAbort = onAbort;
            ResolveOnDestroy = resolveOnDestroy;
            return new ValueTask<AsyncOpResult>(this, _core.Version);
        }

        public void Complete(in AsyncOpResult result) => _core.SetResult(result);

        public AsyncOpResult GetResult(short token)
        {
            var result = _core.GetResult(token);
            _core.Reset();
            Box = null;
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
    private readonly AsyncOpBoxPool _boxPool = new();
    private readonly DeviceCallbackState _callbackState;
    private readonly Timer _pollTimer;
    private readonly TaskCompletionSource<GpuDeviceLostInfo> _lostTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly NativeGpuQueue _queue;
    private List<(AsyncOpWaiter Op, AsyncOpResult Result)>? _settledScratch;

    private nint _handle;
    private nint _adapterHandle;
    private GCHandle _callbackGcHandle;
    private int _callbackRefs = 1;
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
    internal nint Handle => Volatile.Read(ref _handle);
    internal nint AdapterHandle => Volatile.Read(ref _adapterHandle);
    internal AsyncOpBox RentAsyncBox() => _boxPool.Rent();
    internal void ReturnAsyncBox(AsyncOpBox box) => _boxPool.Return(box);

    internal NativeGpuDevice(
        nint handle,
        nint adapterHandle,
        DeviceCallbackState callbackState,
        GCHandle callbackGcHandle,
        nint queueHandle,
        double timestampPeriod,
        HashSet<string> features,
        GpuLimits limits,
        GpuAdapterInfo info,
        string label)
    {
        _handle = handle;
        _adapterHandle = adapterHandle;
        _callbackState = callbackState;
        _callbackGcHandle = callbackGcHandle;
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

    private unsafe bool PollOnce(int nextDelayMs)
    {
        List<(AsyncOpWaiter Op, AsyncOpResult Result)>? settled = null;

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

            wgpuDevicePoll(_handle, 0, null);

            var writeIdx = 0;
            for (var i = 0; i < _pendingOps.Count; i++)
            {
                var op = _pendingOps[i];
                var box = op.Box!;
                if (!box.IsDone)
                {
                    _pendingOps[writeIdx++] = op;
                    continue;
                }

                settled ??= Interlocked.Exchange(ref _settledScratch, null) ?? [];
                settled.Add((op, box.Consume()));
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

    internal ValueTask<AsyncOpResult> WaitAsyncOp(
        AsyncOpBox box,
        Action? onAbort = null,
        bool resolveOnDestroy = false)
    {
        if (onAbort is null && !IsDestroyed && box.IsDone)
            return new ValueTask<AsyncOpResult>(box.Consume());

        ValueTask<AsyncOpResult> task = default;
        bool destroyedNow;
        lock (_pollLock)
        {
            destroyedNow = _destroyed || _handle == 0;
            if (!destroyedNow)
            {
                var waiter = _waiterPool.Count > 0 ? _waiterPool.Pop() : new AsyncOpWaiter(this);
                task = waiter.Arm(box, onAbort, resolveOnDestroy);
                _pendingOps.Add(waiter);
                _pollBackoffMs = 1;
                // Defer polling for abortable MapAsync so a synchronous Unmap() on the next line aborts deterministically.
                if (onAbort is not null && !_timerArmed)
                {
                    _timerArmed = true;
                    _pollTimer.Change(1, Timeout.Infinite);
                }
            }
        }

        if (destroyedNow)
        {
            box.Abandon();
            onAbort?.Invoke();
            return new ValueTask<AsyncOpResult>(resolveOnDestroy ? OkResult : DestroyedResult);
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
        if (!_callbackState.HasPending)
            return;

        _callbackState.Drain(!_lostTcs.Task.IsCompleted, out var errors, out var lostInfo);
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

    public unsafe NativeVulkanHandles? GetVulkanHandles()
    {
        lock (_pollLock)
        {
            if (_destroyed || _handle == 0) return null;
            WgpuNativeVulkanHandles raw = default;
            if (wgpuDeviceGetNativeVulkanHandles(_handle, &raw) == 0)
                return null;
            return new NativeVulkanHandles(
                FormatHex(raw.Instance),
                FormatHex(raw.PhysicalDevice),
                FormatHex(raw.Device),
                FormatHex(raw.Queue),
                raw.QueueFamilyIndex,
                FormatHex(raw.GetInstanceProcAddr),
                FormatHex(raw.GetDeviceProcAddr));
        }
    }

    public void PushErrorScope(GpuErrorFilter filter)
    {
        var h = Handle;
        if (h != 0)
            wgpuDevicePushErrorScope(h, ToErrorFilter(filter));
    }

    public async Task<GpuError?> PopErrorScopeAsync()
    {
        var h = Handle;
        if (h == 0) return null;
        var box = _boxPool.Rent();
        StartPopErrorScope(h, box);
        var res = await WaitAsyncOp(box, onAbort: null, resolveOnDestroy: true).ConfigureAwait(false);
        return res.ErrorType <= WgpuErrorType.NoError ? null : new GpuError(FromErrorType(res.ErrorType), res.Message);
    }

    private static unsafe void StartPopErrorScope(nint device, AsyncOpBox box)
    {
        var cb = new WgpuPopErrorScopeCallbackInfo
        {
            Mode = WgpuCallbackMode.AllowSpontaneous,
            Callback = &WgpuCallbacks.OnPopErrorScope,
            Userdata1 = (void*)box.HandlePtr,
        };
        wgpuDevicePopErrorScope(device, cb);
    }

    public unsafe IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor)
    {
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuBuffer(this, 0, descriptor.Size, descriptor.Usage, mappedAtCreation: false, descriptor.Label);
        using var label = new Utf8Text(descriptor.Label, stackalloc byte[128]);
        fixed (byte* lp = label.Bytes)
        {
            var desc = new WgpuBufferDescriptor
            {
                Label = label.AsView(lp),
                Usage = (ulong)descriptor.Usage,
                Size = descriptor.Size,
                MappedAtCreation = descriptor.MappedAtCreation ? 1u : 0u,
            };
            var h = wgpuDeviceCreateBuffer(dev, &desc);
            return new NativeGpuBuffer(this, h, descriptor.Size, descriptor.Usage, descriptor.MappedAtCreation && h != 0, descriptor.Label);
        }
    }

    public unsafe IGpuTexture CreateTexture(GpuTextureDescriptor descriptor)
    {
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuTexture(0, descriptor, owned: true, ephemeralViews: null);
        var vfCount = descriptor.ViewFormats?.Count ?? 0;
        Span<uint> viewFormats = vfCount <= 16 ? stackalloc uint[vfCount] : new uint[vfCount];
        for (var i = 0; i < vfCount; i++)
            viewFormats[i] = ToTextureFormat(descriptor.ViewFormats![i]);

        using var label = new Utf8Text(descriptor.Label, stackalloc byte[128]);
        fixed (byte* lp = label.Bytes)
        fixed (uint* vfp = viewFormats)
        {
            var desc = new WgpuTextureDescriptor
            {
                Label = label.AsView(lp),
                Usage = (ulong)descriptor.Usage & ~WgpuConst.TextureUsageTransientAttachment,
                Dimension = ToTextureDimension(descriptor.Dimension),
                Size = new WgpuExtent3D(descriptor.Size.Width, descriptor.Size.Height, descriptor.Size.DepthOrArrayLayers),
                Format = ToTextureFormat(descriptor.Format),
                MipLevelCount = descriptor.MipLevelCount,
                SampleCount = descriptor.SampleCount,
                ViewFormatCount = (nuint)vfCount,
                ViewFormats = vfCount > 0 ? vfp : null,
            };
            var h = wgpuDeviceCreateTexture(dev, &desc);
            return new NativeGpuTexture(h, descriptor, owned: true, ephemeralViews: null);
        }
    }

    public unsafe IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null)
    {
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuSampler(0, descriptor?.Label ?? string.Empty);
        using var label = new Utf8Text(descriptor?.Label, stackalloc byte[128]);
        fixed (byte* lp = label.Bytes)
        {
            var desc = descriptor is null
                ? new WgpuSamplerDescriptor
                {
                    AddressModeU = 1u,
                    AddressModeV = 1u,
                    AddressModeW = 1u,
                    MagFilter = 1u,
                    MinFilter = 1u,
                    MipmapFilter = 1u,
                    LodMaxClamp = 32f,
                    MaxAnisotropy = 1,
                }
                : new WgpuSamplerDescriptor
                {
                    Label = label.AsView(lp),
                    AddressModeU = ToAddressMode(descriptor.AddressModeU),
                    AddressModeV = ToAddressMode(descriptor.AddressModeV),
                    AddressModeW = ToAddressMode(descriptor.AddressModeW),
                    MagFilter = ToFilterMode(descriptor.MagFilter),
                    MinFilter = ToFilterMode(descriptor.MinFilter),
                    MipmapFilter = ToFilterMode(descriptor.MipmapFilter),
                    LodMinClamp = descriptor.LodMinClamp,
                    LodMaxClamp = descriptor.LodMaxClamp,
                    Compare = descriptor.Compare is { } cmp ? ToCompareFunction(cmp) : 0u,
                    MaxAnisotropy = descriptor.MaxAnisotropy,
                };
            return new NativeGpuSampler(wgpuDeviceCreateSampler(dev, &desc), descriptor?.Label ?? string.Empty);
        }
    }

    public unsafe IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor)
    {
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuBindGroupLayout(0, descriptor.Label);
        var count = descriptor.Entries.Count;
        Span<WgpuBindGroupLayoutEntry> entries = count <= 16
            ? stackalloc WgpuBindGroupLayoutEntry[count]
            : new WgpuBindGroupLayoutEntry[count];

        for (var i = 0; i < count; i++)
        {
            var src = descriptor.Entries[i];
            WgpuBindGroupLayoutEntry dst = default;
            dst.Binding = src.Binding;
            dst.Visibility = (ulong)src.Visibility;
            if (src.Buffer is { } b)
            {
                dst.Buffer = new WgpuBufferBindingLayout
                {
                    Type = ToBufferBindingType(b.Type),
                    HasDynamicOffset = b.HasDynamicOffset ? 1u : 0u,
                    MinBindingSize = b.MinBindingSize,
                };
            }
            if (src.Sampler is { } sm)
            {
                dst.Sampler = new WgpuSamplerBindingLayout { Type = ToSamplerBindingType(sm.Type) };
            }
            if (src.Texture is { } tx)
            {
                dst.Texture = new WgpuTextureBindingLayout
                {
                    SampleType = ToTextureSampleType(tx.SampleType),
                    ViewDimension = ToTextureViewDimension(tx.ViewDimension),
                    Multisampled = tx.Multisampled ? 1u : 0u,
                };
            }
            if (src.StorageTexture is { } st)
            {
                dst.StorageTexture = new WgpuStorageTextureBindingLayout
                {
                    Access = ToStorageTextureAccess(st.Access),
                    Format = ToTextureFormat(st.Format),
                    ViewDimension = ToTextureViewDimension(st.ViewDimension),
                };
            }
            entries[i] = dst;
        }

        using var label = new Utf8Text(descriptor.Label, stackalloc byte[128]);
        fixed (byte* lp = label.Bytes)
        fixed (WgpuBindGroupLayoutEntry* ep = entries)
        {
            var desc = new WgpuBindGroupLayoutDescriptor
            {
                Label = label.AsView(lp),
                EntryCount = (nuint)count,
                Entries = count > 0 ? ep : null,
            };
            return new NativeGpuBindGroupLayout(wgpuDeviceCreateBindGroupLayout(dev, &desc), descriptor.Label);
        }
    }

    public unsafe IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor)
    {
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuPipelineLayout(0, descriptor.Label);
        var count = descriptor.BindGroupLayouts.Count;
        Span<nint> bgls = count <= 16 ? stackalloc nint[count] : new nint[count];
        for (var i = 0; i < count; i++)
        {
            var bglH = GpuUnwrap.Unwrap<NativeGpuBindGroupLayout>(descriptor.BindGroupLayouts[i]).Handle;
            if (bglH == 0)
                return new NativeGpuPipelineLayout(0, descriptor.Label);
            bgls[i] = bglH;
        }

        using var label = new Utf8Text(descriptor.Label, stackalloc byte[128]);
        fixed (byte* lp = label.Bytes)
        fixed (nint* bp = bgls)
        {
            var desc = new WgpuPipelineLayoutDescriptor
            {
                Label = label.AsView(lp),
                BindGroupLayoutCount = (nuint)count,
                BindGroupLayouts = count > 0 ? bp : null,
            };
            return new NativeGpuPipelineLayout(wgpuDeviceCreatePipelineLayout(dev, &desc), descriptor.Label);
        }
    }

    public unsafe IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor)
    {
        var src = descriptor.Entries;
        var count = src.Count;
        Span<WgpuBindGroupEntry> entries = count <= 32
            ? stackalloc WgpuBindGroupEntry[count]
            : new WgpuBindGroupEntry[count];
        var hasNullResource = false;

        for (var i = 0; i < count; i++)
        {
            var e = src[i];
            WgpuBindGroupEntry dst = default;
            dst.Binding = e.Binding;
            dst.Size = WgpuConst.WholeSize;
            if (e.Buffer is not null)
            {
                dst.Buffer = GpuUnwrap.Unwrap<NativeGpuBuffer>(e.Buffer).Handle;
                dst.Offset = e.Offset;
                dst.Size = e.Size ?? WgpuConst.WholeSize;
                if (dst.Buffer == 0) hasNullResource = true;
            }
            else if (e.Sampler is not null)
            {
                dst.Sampler = GpuUnwrap.Unwrap<NativeGpuSampler>(e.Sampler).Handle;
                if (dst.Sampler == 0) hasNullResource = true;
            }
            else if (e.TextureView is not null)
            {
                dst.TextureView = GpuUnwrap.Unwrap<NativeGpuTextureView>(e.TextureView).Handle;
                if (dst.TextureView == 0) hasNullResource = true;
            }
            else
            {
                throw new ArgumentException($"BindGroup entry for binding {e.Binding} must specify Buffer, Sampler, or TextureView.");
            }
            entries[i] = dst;
        }

        var dev = Handle;
        var layoutHandle = GpuUnwrap.Unwrap<NativeGpuBindGroupLayout>(descriptor.Layout).Handle;
        if (dev == 0 || layoutHandle == 0 || hasNullResource)
            return new NativeGpuBindGroup(0, descriptor.Label);
        using var label = new Utf8Text(descriptor.Label, stackalloc byte[128]);
        fixed (byte* lp = label.Bytes)
        fixed (WgpuBindGroupEntry* ep = entries)
        {
            var desc = new WgpuBindGroupDescriptor
            {
                Label = label.AsView(lp),
                Layout = layoutHandle,
                EntryCount = (nuint)count,
                Entries = count > 0 ? ep : null,
            };
            return new NativeGpuBindGroup(wgpuDeviceCreateBindGroup(dev, &desc), descriptor.Label);
        }
    }

    public unsafe IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor)
    {
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuShaderModule(0, descriptor.Label, descriptor.Code, Task.FromResult<GpuError?>(null));
        nint h;
        Task<GpuError?> errorTask;
        using (var label = new Utf8Text(descriptor.Label, stackalloc byte[128]))
        using (var code = new Utf8Text(descriptor.Code, stackalloc byte[256]))
        fixed (byte* lp = label.Bytes)
        fixed (byte* cp = code.Bytes)
        {
            var wgsl = new WgpuShaderSourceWgsl
            {
                Chain = new WgpuChainedStruct { SType = WgpuSType.ShaderSourceWgsl },
                Code = code.AsView(cp),
            };
            var desc = new WgpuShaderModuleDescriptor
            {
                NextInChain = &wgsl.Chain,
                Label = label.AsView(lp),
            };
            wgpuDevicePushErrorScope(dev, ToErrorFilter(GpuErrorFilter.Validation));
            // Enforce Naga runtime bounds and loop checks unless the caller explicitly opts in to Trusted.
            h = descriptor.Trusted
                ? wgpuDeviceCreateShaderModuleTrusted(dev, &desc, WgpuConst.ShaderRuntimeChecksNone)
                : wgpuDeviceCreateShaderModule(dev, &desc);
            errorTask = PopErrorScopeAsync();
        }
        return new NativeGpuShaderModule(h, descriptor.Label, descriptor.Code, errorTask);
    }

    public unsafe IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor)
    {
        var dev = Handle;
        var layoutH = descriptor.Layout is null ? 0 : GpuUnwrap.Unwrap<NativeGpuPipelineLayout>(descriptor.Layout).Handle;
        var moduleH = GpuUnwrap.Unwrap<NativeGpuShaderModule>(descriptor.Compute.Module).Handle;
        if (dev == 0 || moduleH == 0 || (descriptor.Layout is not null && layoutH == 0))
            return new NativeGpuComputePipeline(0, descriptor.Label);
        var keyBuf = PackConstants(descriptor.Compute.Constants, out var consts, out var keySlices);
        try
        {
            using var label = new Utf8Text(descriptor.Label, stackalloc byte[128]);
            using var ep = new Utf8Text(descriptor.Compute.EntryPoint, stackalloc byte[64]);
            fixed (byte* lp = label.Bytes)
            fixed (byte* epp = ep.Bytes)
            fixed (byte* kp = keyBuf)
            fixed (WgpuConstantEntry* cp = consts)
            {
                BindConstantKeyPointers(consts, keySlices, kp);
                var desc = new WgpuComputePipelineDescriptor
                {
                    Label = label.AsView(lp),
                    Layout = layoutH,
                    Compute = new WgpuComputeState
                    {
                        Module = moduleH,
                        EntryPoint = ep.AsView(epp, nullIfEmpty: true),
                        ConstantCount = (nuint)(consts?.Length ?? 0),
                        Constants = cp,
                    },
                };
                return new NativeGpuComputePipeline(wgpuDeviceCreateComputePipeline(dev, &desc), descriptor.Label);
            }
        }
        finally
        {
            if (keyBuf is not null)
                ArrayPool<byte>.Shared.Return(keyBuf);
        }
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

    public unsafe IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor)
    {
        var dev = Handle;
        var layoutH = descriptor.Layout is null ? 0 : GpuUnwrap.Unwrap<NativeGpuPipelineLayout>(descriptor.Layout).Handle;
        var vertH = GpuUnwrap.Unwrap<NativeGpuShaderModule>(descriptor.Vertex.Module).Handle;
        var fragH = descriptor.Fragment is null ? 0 : GpuUnwrap.Unwrap<NativeGpuShaderModule>(descriptor.Fragment.Module).Handle;
        if (dev == 0 || vertH == 0 || (descriptor.Fragment is not null && fragH == 0) || (descriptor.Layout is not null && layoutH == 0))
            return new NativeGpuRenderPipeline(0, descriptor.Label);

        var vbufSrc = descriptor.Vertex.Buffers;
        var vbufCount = vbufSrc?.Count ?? 0;
        var totalAttrs = 0;
        for (var i = 0; i < vbufCount; i++)
            totalAttrs += vbufSrc![i]?.Attributes.Count ?? 0;

        Span<WgpuVertexBufferLayout> vbufs = vbufCount <= 8
            ? stackalloc WgpuVertexBufferLayout[vbufCount]
            : new WgpuVertexBufferLayout[vbufCount];
        Span<WgpuVertexAttribute> vattrs = totalAttrs <= 32
            ? stackalloc WgpuVertexAttribute[totalAttrs]
            : new WgpuVertexAttribute[totalAttrs];
        Span<int> attrStarts = vbufCount <= 8 ? stackalloc int[vbufCount] : new int[vbufCount];

        var attrCursor = 0;
        for (var i = 0; i < vbufCount; i++)
        {
            var b = vbufSrc![i];
            if (b is null) continue;
            attrStarts[i] = attrCursor;
            var attrs = b.Attributes;
            for (var a = 0; a < attrs.Count; a++)
            {
                var srcAttr = attrs[a];
                vattrs[attrCursor++] = new WgpuVertexAttribute
                {
                    Format = ToVertexFormat(srcAttr.Format),
                    Offset = srcAttr.Offset,
                    ShaderLocation = srcAttr.ShaderLocation,
                };
            }
            vbufs[i] = new WgpuVertexBufferLayout
            {
                StepMode = ToVertexStepMode(b.StepMode),
                ArrayStride = b.ArrayStride,
                AttributeCount = (nuint)attrs.Count,
            };
        }

        var targetSrc = descriptor.Fragment?.Targets;
        var targetCount = targetSrc?.Count ?? 0;
        Span<WgpuColorTargetState> targets = targetCount <= 8
            ? stackalloc WgpuColorTargetState[targetCount]
            : new WgpuColorTargetState[targetCount];
        Span<WgpuBlendState> blends = targetCount <= 8
            ? stackalloc WgpuBlendState[targetCount]
            : new WgpuBlendState[targetCount];

        var vKeyBuf = PackConstants(descriptor.Vertex.Constants, out var vConsts, out var vSlices);
        var fKeyBuf = PackConstants(descriptor.Fragment?.Constants, out var fConsts, out var fSlices);
        try
        {
            using var label = new Utf8Text(descriptor.Label, stackalloc byte[128]);
            using var vEp = new Utf8Text(descriptor.Vertex.EntryPoint, stackalloc byte[64]);
            using var fEp = new Utf8Text(descriptor.Fragment?.EntryPoint, stackalloc byte[64]);
            fixed (byte* lp = label.Bytes)
            fixed (byte* vepp = vEp.Bytes)
            fixed (byte* fepp = fEp.Bytes)
            fixed (byte* vkp = vKeyBuf)
            fixed (byte* fkp = fKeyBuf)
            fixed (WgpuConstantEntry* vcp = vConsts)
            fixed (WgpuConstantEntry* fcp = fConsts)
            fixed (WgpuVertexBufferLayout* vbp = vbufs)
            fixed (WgpuVertexAttribute* vap = vattrs)
            fixed (WgpuColorTargetState* tp = targets)
            fixed (WgpuBlendState* blp = blends)
            {
                BindConstantKeyPointers(vConsts, vSlices, vkp);
                BindConstantKeyPointers(fConsts, fSlices, fkp);

                for (var i = 0; i < vbufCount; i++)
                {
                    if (vbufs[i].AttributeCount > 0)
                        vbufs[i].Attributes = vap + attrStarts[i];
                }

                WgpuPrimitiveState primitive = default;
                if (descriptor.Primitive is { } pr)
                {
                    primitive = new WgpuPrimitiveState
                    {
                        Topology = ToPrimitiveTopology(pr.Topology),
                        StripIndexFormat = pr.StripIndexFormat is { } sif ? ToIndexFormat(sif) : 0u,
                        FrontFace = ToFrontFace(pr.FrontFace),
                        CullMode = ToCullMode(pr.CullMode),
                        UnclippedDepth = pr.UnclippedDepth ? 1u : 0u,
                    };
                }

                WgpuDepthStencilState ds = default;
                WgpuDepthStencilState* dsPtr = null;
                if (descriptor.DepthStencil is { } d)
                {
                    ds = new WgpuDepthStencilState
                    {
                        Format = ToTextureFormat(d.Format),
                        DepthWriteEnabled = d.DepthWriteEnabled is { } dwe
                            ? (dwe ? WgpuOptionalBool.True : WgpuOptionalBool.False)
                            : WgpuOptionalBool.Undefined,
                        DepthCompare = d.DepthCompare is { } dc ? ToCompareFunction(dc) : 0u,
                        StencilFront = d.StencilFront is { } sf ? MapStencilFace(sf) : default,
                        StencilBack = d.StencilBack is { } sb ? MapStencilFace(sb) : default,
                        StencilReadMask = d.StencilReadMask,
                        StencilWriteMask = d.StencilWriteMask,
                        DepthBias = d.DepthBias,
                        DepthBiasSlopeScale = d.DepthBiasSlopeScale,
                        DepthBiasClamp = d.DepthBiasClamp,
                    };
                    dsPtr = &ds;
                }

                var ms = descriptor.Multisample is { } m
                    ? new WgpuMultisampleState
                    {
                        Count = m.Count,
                        Mask = m.Mask,
                        AlphaToCoverageEnabled = m.AlphaToCoverageEnabled ? 1u : 0u,
                    }
                    : new WgpuMultisampleState { Count = 1, Mask = 0xFFFFFFFFu };

                WgpuFragmentState frag = default;
                WgpuFragmentState* fragPtr = null;
                if (descriptor.Fragment is not null)
                {
                    for (var i = 0; i < targetCount; i++)
                    {
                        var t = targetSrc![i];
                        if (t is null)
                        {
                            targets[i] = new WgpuColorTargetState { WriteMask = (ulong)GpuColorWrite.All };
                            continue;
                        }
                        WgpuBlendState* blendPtr = null;
                        if (t.Blend is { } bl)
                        {
                            blends[i] = new WgpuBlendState
                            {
                                Color = MapBlendComponent(bl.Color),
                                Alpha = MapBlendComponent(bl.Alpha),
                            };
                            blendPtr = blp + i;
                        }
                        targets[i] = new WgpuColorTargetState
                        {
                            Format = ToTextureFormat(t.Format),
                            Blend = blendPtr,
                            WriteMask = (ulong)t.WriteMask,
                        };
                    }
                    frag = new WgpuFragmentState
                    {
                        Module = fragH,
                        EntryPoint = fEp.AsView(fepp, nullIfEmpty: true),
                        ConstantCount = (nuint)(fConsts?.Length ?? 0),
                        Constants = fcp,
                        TargetCount = (nuint)targetCount,
                        Targets = targetCount > 0 ? tp : null,
                    };
                    fragPtr = &frag;
                }

                var desc = new WgpuRenderPipelineDescriptor
                {
                    Label = label.AsView(lp),
                    Layout = layoutH,
                    Vertex = new WgpuVertexState
                    {
                        Module = vertH,
                        EntryPoint = vEp.AsView(vepp, nullIfEmpty: true),
                        ConstantCount = (nuint)(vConsts?.Length ?? 0),
                        Constants = vcp,
                        BufferCount = (nuint)vbufCount,
                        Buffers = vbufCount > 0 ? vbp : null,
                    },
                    Primitive = primitive,
                    DepthStencil = dsPtr,
                    Multisample = ms,
                    Fragment = fragPtr,
                };
                return new NativeGpuRenderPipeline(wgpuDeviceCreateRenderPipeline(dev, &desc), descriptor.Label);
            }
        }
        finally
        {
            if (vKeyBuf is not null) ArrayPool<byte>.Shared.Return(vKeyBuf);
            if (fKeyBuf is not null) ArrayPool<byte>.Shared.Return(fKeyBuf);
        }
    }

    private static WgpuStencilFaceState MapStencilFace(GpuStencilFaceState f) => new()
    {
        Compare = ToCompareFunction(f.Compare),
        FailOp = ToStencilOp(f.FailOp),
        DepthFailOp = ToStencilOp(f.DepthFailOp),
        PassOp = ToStencilOp(f.PassOp),
    };

    private static WgpuBlendComponent MapBlendComponent(GpuBlendComponent c) => new()
    {
        Operation = ToBlendOp(c.Operation),
        SrcFactor = ToBlendFactor(c.SrcFactor),
        DstFactor = ToBlendFactor(c.DstFactor),
    };

    private static byte[]? PackConstants(
        IReadOnlyDictionary<string, double>? constants,
        out WgpuConstantEntry[]? entries,
        out (int Offset, int Length)[]? slices)
    {
        if (constants is null || constants.Count == 0)
        {
            entries = null;
            slices = null;
            return null;
        }
        var totalBytes = 0;
        foreach (var kv in constants)
            totalBytes += Encoding.UTF8.GetByteCount(kv.Key);

        var buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, totalBytes));
        entries = new WgpuConstantEntry[constants.Count];
        slices = new (int, int)[constants.Count];
        var idx = 0;
        var pos = 0;
        foreach (var kv in constants)
        {
            var written = Encoding.UTF8.GetBytes(kv.Key, buf.AsSpan(pos));
            slices[idx] = (pos, written);
            entries[idx] = new WgpuConstantEntry { Value = kv.Value };
            pos += written;
            idx++;
        }
        return buf;
    }

    private static unsafe void BindConstantKeyPointers(
        WgpuConstantEntry[]? entries,
        (int Offset, int Length)[]? slices,
        byte* keyBase)
    {
        if (entries is null || slices is null) return;
        for (var i = 0; i < entries.Length; i++)
        {
            var (off, len) = slices[i];
            entries[i].Key = len == 0 ? default : new WgpuStringView(keyBase + off, (nuint)len);
        }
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

    public unsafe IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuCommandEncoder(0, label);
        using var lbl = new Utf8Text(label, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
        {
            var desc = new WgpuCommandEncoderDescriptor { Label = lbl.AsView(lp) };
            return new NativeGpuCommandEncoder(wgpuDeviceCreateCommandEncoder(dev, &desc), label);
        }
    }

    public unsafe IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor)
    {
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuRenderBundleEncoder(0, descriptor.Label);
        var count = descriptor.ColorFormats.Count;
        Span<uint> formats = count <= 8 ? stackalloc uint[count] : new uint[count];
        for (var i = 0; i < count; i++)
            formats[i] = descriptor.ColorFormats[i] is { } cf ? ToTextureFormat(cf) : 0u;

        using var lbl = new Utf8Text(descriptor.Label, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
        fixed (uint* fp = formats)
        {
            var desc = new WgpuRenderBundleEncoderDescriptor
            {
                Label = lbl.AsView(lp),
                ColorFormatCount = (nuint)count,
                ColorFormats = count > 0 ? fp : null,
                DepthStencilFormat = descriptor.DepthStencilFormat is { } dsf ? ToTextureFormat(dsf) : 0u,
                SampleCount = descriptor.SampleCount,
                DepthReadOnly = descriptor.DepthReadOnly ? 1u : 0u,
                StencilReadOnly = descriptor.StencilReadOnly ? 1u : 0u,
            };
            return new NativeGpuRenderBundleEncoder(wgpuDeviceCreateRenderBundleEncoder(dev, &desc), descriptor.Label);
        }
    }

    public unsafe IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor)
    {
        var dev = Handle;
        if (dev == 0)
            return new NativeGpuQuerySet(0, descriptor.Type, descriptor.Count, descriptor.Label);
        using var lbl = new Utf8Text(descriptor.Label, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
        {
            var desc = new WgpuQuerySetDescriptor
            {
                Label = lbl.AsView(lp),
                Type = ToQueryType(descriptor.Type),
                Count = descriptor.Count,
            };
            return new NativeGpuQuerySet(wgpuDeviceCreateQuerySet(dev, &desc), descriptor.Type, descriptor.Count, descriptor.Label);
        }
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
            _callbackState.RecordLost(WgpuDeviceLostReason.Destroyed, "device was destroyed", signalPending: false);
            if (_handle != 0)
                wgpuDeviceDestroy(_handle);
        }
        _pollTimer.Dispose();
        _boxPool.Dispose();

        for (var i = 0; i < pending.Length; i++)
        {
            var op = pending[i];
            op.Box?.Abandon();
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
        ReleaseNativeHandles();
        GC.SuppressFinalize(this);
    }

    internal bool TryAddCallbackRef()
    {
        while (true)
        {
            var cur = Volatile.Read(ref _callbackRefs);
            if (cur <= 0) return false;
            if (Interlocked.CompareExchange(ref _callbackRefs, cur + 1, cur) == cur)
                return true;
        }
    }

    internal void ReleaseCallbackRef()
    {
        if (Interlocked.Decrement(ref _callbackRefs) != 0)
            return;
        GCHandle cbHandle;
        lock (_pollLock)
        {
            cbHandle = _callbackGcHandle;
            _callbackGcHandle = default;
        }
        if (cbHandle.IsAllocated)
            cbHandle.Free();
    }

    private void ReleaseNativeHandles()
    {
        nint dev;
        nint adapter;
        bool hadOwnerRef;
        lock (_pollLock)
        {
            hadOwnerRef = !_disposed;
            _disposed = true;
            _timerArmed = false;
            dev = _handle;
            adapter = _adapterHandle;
            _handle = 0;
            _adapterHandle = 0;
        }
        _boxPool.Dispose();
        // Release WGPUDevice before dropping callback ref so any drop callbacks observe a valid GCHandle
        // until the last managed holder (including NativeCanvasContext) releases its WGPUDevice ref.
        if (dev != 0)
            wgpuDeviceRelease(dev);
        if (hadOwnerRef)
            ReleaseCallbackRef();
        if (adapter != 0)
            wgpuAdapterRelease(adapter);
    }
}

public sealed class NativeGpuQueue : IGpuQueue
{
    private readonly NativeGpuDevice _device;
    private nint _handle;

    public double TimestampPeriod { get; }

    internal NativeGpuQueue(NativeGpuDevice device, nint handle, double timestampPeriod)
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
            wgpuQueueSubmit(h, 0, null);
        }
        else
        {
            Span<nint> bufs = count <= 16 ? stackalloc nint[count] : new nint[count];
            var valid = 0;
            for (var i = 0; i < count; i++)
            {
                var cbH = GpuUnwrap.Unwrap<NativeGpuCommandBuffer>(commandBuffers[i]).Handle;
                if (cbH != 0)
                    bufs[valid++] = cbH;
            }
            if (valid == 0) return;
            fixed (nint* p = bufs)
                wgpuQueueSubmit(h, (nuint)valid, p);
        }
        _device.DrainEvents();
    }

    public unsafe void WriteBuffer(IGpuBuffer buffer, ulong bufferOffset, ReadOnlySpan<byte> data)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle;
        if (bufH == 0) return;
        fixed (byte* p = data)
            wgpuQueueWriteBuffer(h, bufH, bufferOffset, p, (nuint)data.Length);
    }

    public unsafe void WriteTexture(
        in GpuTexelCopyTextureInfo destination,
        ReadOnlySpan<byte> data,
        in GpuTexelCopyBufferLayout dataLayout,
        GpuExtent3D size)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0) return;
        var dst = MapCopyTexture(destination);
        if (dst.Texture == 0) return;
        var layout = MapCopyLayout(dataLayout.Offset, dataLayout.BytesPerRow, dataLayout.RowsPerImage);
        var ext = new WgpuExtent3D(size.Width, size.Height, size.DepthOrArrayLayers);
        fixed (byte* p = data)
            wgpuQueueWriteTexture(h, &dst, p, (nuint)data.Length, &layout, &ext);
    }

    internal static WgpuTexelCopyTextureInfo MapCopyTexture(in GpuTexelCopyTextureInfo info) => new()
    {
        Texture = GpuUnwrap.Unwrap<NativeGpuTexture>(info.Texture).Handle,
        MipLevel = info.MipLevel,
        Origin = new WgpuOrigin3D(info.Origin.X, info.Origin.Y, info.Origin.Z),
        Aspect = ToTextureAspect(info.Aspect),
    };

    internal static WgpuTexelCopyBufferLayout MapCopyLayout(ulong offset, uint? bytesPerRow, uint? rowsPerImage) => new()
    {
        Offset = offset,
        BytesPerRow = bytesPerRow is null or 0 ? WgpuConst.CopyStrideUndefined : bytesPerRow.Value,
        RowsPerImage = rowsPerImage is null or 0 ? WgpuConst.CopyStrideUndefined : rowsPerImage.Value,
    };

    public async Task OnSubmittedWorkDoneAsync()
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0 || _device.IsDestroyed) return;
        var box = _device.RentAsyncBox();
        StartQueueWorkDone(h, box);
        var res = await _device.WaitAsyncOp(box, onAbort: null, resolveOnDestroy: true).ConfigureAwait(false);
        if (!res.Ok)
            throw new GpuException(string.IsNullOrEmpty(res.Message) ? "queue.onSubmittedWorkDone failed" : res.Message);
    }

    private static unsafe void StartQueueWorkDone(nint queue, AsyncOpBox box)
    {
        var cb = new WgpuQueueWorkDoneCallbackInfo
        {
            Mode = WgpuCallbackMode.AllowSpontaneous,
            Callback = &WgpuCallbacks.OnQueueWorkDone,
            Userdata1 = (void*)box.HandlePtr,
        };
        wgpuQueueOnSubmittedWorkDone(queue, cb);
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
            wgpuQueueRelease(h);
    }
}

public sealed class NativeGpuBuffer : IGpuBuffer
{
    private readonly NativeGpuDevice _device;
    private readonly Lock _mapLock = new();
    private nint _handle;
    private GpuMapMode _mapMode;
    private ulong _mapOffset;
    private ulong _mapSize;
    private long _mapGen;
    private bool _destroyed;
    private List<IDisposable>? _mappedRanges;

    public string Label { get; set; }
    public ulong Size { get; }
    public GpuBufferUsage Usage { get; }
    public GpuBufferMapState MapState { get; private set; }

    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuBuffer(
        NativeGpuDevice device,
        nint handle,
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
        nint handle;
        lock (_mapLock)
        {
            if (_destroyed || _device.IsDestroyed || _handle == 0)
                throw new GpuAbortException("Buffer or device was destroyed.");
            if (MapState != GpuBufferMapState.Unmapped)
                throw new GpuException("Buffer is already mapped or pending.");

            if (offset > Size)
                throw new GpuException($"MapAsync offset ({offset}) exceeds buffer size ({Size}).");
            actualSize = size ?? (Size - offset);
            if (actualSize > Size - offset)
                throw new GpuException($"MapAsync range ({offset}..+{actualSize}) exceeds buffer size ({Size}).");
            gen = ++_mapGen;
            MapState = GpuBufferMapState.Pending;
            handle = _handle;
        }

        var box = _device.RentAsyncBox();
        var handedToWait = false;
        try
        {
            StartBufferMap(handle, mode, offset, actualSize, box);
            handedToWait = true;
            var res = await _device.WaitAsyncOp(box, () =>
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
            if (!handedToWait)
                _device.ReturnAsyncBox(box);
            lock (_mapLock)
            {
                if (_mapGen == gen && MapState == GpuBufferMapState.Pending)
                    MapState = GpuBufferMapState.Unmapped;
            }
            throw;
        }
    }

    private static unsafe void StartBufferMap(nint buffer, GpuMapMode mode, ulong offset, ulong size, AsyncOpBox box)
    {
        var cb = new WgpuBufferMapCallbackInfo
        {
            Mode = WgpuCallbackMode.AllowSpontaneous,
            Callback = &WgpuCallbacks.OnBufferMap,
            Userdata1 = (void*)box.HandlePtr,
        };
        wgpuBufferMapAsync(buffer, (ulong)mode, checked((nuint)offset), checked((nuint)size), cb);
    }

    public unsafe Span<byte> GetMappedRange(ulong offset = 0, ulong? size = null)
    {
        lock (_mapLock)
        {
            var ptr = GetMappedPointerLocked(offset, size, out var len, out var isReadOnly);
            if (len == 0) return Span<byte>.Empty;
            // Snapshot read-only mappings under lock so callers cannot write through wgpu's const pointer.
            return isReadOnly ? new ReadOnlySpan<byte>(ptr, len).ToArray() : new Span<byte>(ptr, len);
        }
    }

    public unsafe Memory<byte> GetMappedMemory(ulong offset = 0, ulong? size = null)
    {
        lock (_mapLock)
        {
            var ptr = GetMappedPointerLocked(offset, size, out var len, out var isReadOnly);
            if (len == 0) return Memory<byte>.Empty;
            MemoryManager<byte> manager = isReadOnly
                ? new ReadOnlyMappedMemory(new ReadOnlySpan<byte>(ptr, len).ToArray())
                : new NativeMappedMemory(ptr, len);
            _mappedRanges ??= [];
            _mappedRanges.Add(manager);
            return manager.Memory;
        }
    }

    private unsafe void* GetMappedPointerLocked(ulong offset, ulong? size, out int length, out bool isReadOnly)
    {
        if (MapState != GpuBufferMapState.Mapped)
            throw new GpuException("Buffer is not mapped.");
        if (offset < _mapOffset || offset - _mapOffset > _mapSize)
            throw new GpuException($"Mapped range offset ({offset}) is outside mapped region ({_mapOffset}..+{_mapSize}).");
        var avail = _mapSize - (offset - _mapOffset);
        var actualSize = size ?? avail;
        if (actualSize > avail)
            throw new GpuException($"Mapped range ({offset}..+{actualSize}) exceeds mapped region ({_mapOffset}..+{_mapSize}).");
        isReadOnly = _mapMode == GpuMapMode.Read;
        if (actualSize == 0)
        {
            length = 0;
            return null;
        }
        var handle = _handle;
        if (handle == 0)
            throw new GpuException("Buffer has been disposed.");
        var off = checked((nuint)offset);
        var len = checked((nuint)actualSize);
        var raw = isReadOnly
            ? wgpuBufferGetConstMappedRange(handle, off, len)
            : wgpuBufferGetMappedRange(handle, off, len);
        if (raw is null)
            throw new GpuException("getMappedRange returned null pointer.");
        length = checked((int)actualSize);
        return raw;
    }

    private sealed class ReadOnlyMappedMemory(byte[] data) : MemoryManager<byte>
    {
        private byte[]? _data = data;

        public override Span<byte> GetSpan() =>
            Volatile.Read(ref _data) ?? throw new ObjectDisposedException(nameof(ReadOnlyMappedMemory), "Mapped buffer range is no longer valid.");

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            var d = Volatile.Read(ref _data) ?? throw new ObjectDisposedException(nameof(ReadOnlyMappedMemory), "Mapped buffer range is no longer valid.");
            if ((uint)elementIndex > (uint)d.Length)
                throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return d.AsMemory(elementIndex).Pin();
        }

        public override void Unpin() { }
        protected override void Dispose(bool disposing) => Volatile.Write(ref _data, null);
    }

    public void Unmap()
    {
        lock (_mapLock)
        {
            _mapGen++;
            InvalidateMappedRangesLocked();
            if (_handle != 0 && MapState != GpuBufferMapState.Unmapped)
                wgpuBufferUnmap(_handle);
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
                wgpuBufferDestroy(_handle);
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
            _mappedRanges[i].Dispose();
        _mappedRanges.Clear();
    }

    private void ReleaseHandle()
    {
        nint h;
        lock (_mapLock)
        {
            h = _handle;
            _handle = 0;
        }
        if (h != 0)
            wgpuBufferRelease(h);
    }
}

public sealed class NativeGpuTextureView : INativeGpuTextureView
{
    private readonly bool _ownedByParent;
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuTextureView(nint handle, string label, bool ownedByParent = false)
    {
        _handle = handle;
        Label = label;
        _ownedByParent = ownedByParent;
    }

    ~NativeGpuTextureView() => ReleaseHandle();

    public ulong GetVulkanImageView()
    {
        var h = Handle;
        return h == 0 ? 0 : wgpuTextureViewGetNativeVulkanImageView(h);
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
            wgpuTextureViewRelease(h);
    }
}

public sealed unsafe class NativeGpuTexture : INativeGpuTexture
{
    private readonly bool _owned;
    private readonly List<NativeGpuTextureView>? _ephemeralViews;
    private NativeGpuTextureView? _defaultView;
    private nint _handle;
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

    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuTexture(
        nint handle,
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

            var defaultH = wgpuTextureCreateView(h, null);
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

        nint viewH = 0;
        if (h != 0)
        {
            if (descriptor is null)
            {
                viewH = wgpuTextureCreateView(h, null);
            }
            else
            {
                using var lbl = new Utf8Text(descriptor.Label, stackalloc byte[128]);
                fixed (byte* lp = lbl.Bytes)
                {
                    var desc = new WgpuTextureViewDescriptor
                    {
                        Label = lbl.AsView(lp, nullIfEmpty: true),
                        Format = descriptor.Format is { } f ? ToTextureFormat(f) : 0u,
                        Dimension = descriptor.Dimension is { } d ? ToTextureViewDimension(d) : 0u,
                        BaseMipLevel = descriptor.BaseMipLevel,
                        MipLevelCount = descriptor.MipLevelCount ?? WgpuConst.MipLevelCountUndefined,
                        BaseArrayLayer = descriptor.BaseArrayLayer,
                        ArrayLayerCount = descriptor.ArrayLayerCount ?? WgpuConst.ArrayLayerCountUndefined,
                        Aspect = ToTextureAspect(descriptor.Aspect),
                        Usage = (ulong)descriptor.Usage & ~WgpuConst.TextureUsageTransientAttachment,
                    };
                    viewH = wgpuTextureCreateView(h, &desc);
                }
            }
        }
        var view = new NativeGpuTextureView(viewH, descriptor?.Label ?? string.Empty);
        _ephemeralViews?.Add(view);
        return view;
    }

    public ulong GetVulkanImage()
    {
        if (Volatile.Read(ref _destroyed)) return 0;
        var h = Handle;
        return h == 0 ? 0 : wgpuTextureGetNativeVulkanImage(h);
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
            wgpuTextureDestroy(h);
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

    private void ReleaseDefaultView() =>
        Interlocked.Exchange(ref _defaultView, null)?.DisposeOwned();

    private void ReleaseHandle()
    {
        ReleaseDefaultView();
        if (!_owned) return;
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
            wgpuTextureRelease(h);
    }
}

public sealed class NativeGpuSampler : IGpuSampler
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuSampler(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuSampler() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuSamplerRelease(h);
    }
}

public sealed class NativeGpuBindGroupLayout : IGpuBindGroupLayout
{
    private readonly bool _ownedByParent;
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuBindGroupLayout(nint handle, string label, bool ownedByParent = false)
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
        if (h != 0) wgpuBindGroupLayoutRelease(h);
    }
}

internal struct BindGroupLayoutCache
{
    private Lock? _lock;
    private NativeGpuBindGroupLayout?[]? _items;

    public NativeGpuBindGroupLayout GetOrAdd(nint pipelineHandle, uint index, Func<nint, uint, nint> fetch)
    {
        if (pipelineHandle == 0 || index >= 64)
            return new NativeGpuBindGroupLayout(pipelineHandle == 0 ? 0 : fetch(pipelineHandle, index), string.Empty);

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
        NativeGpuBindGroupLayout?[]? items;
        var sync = Volatile.Read(ref _lock);
        if (sync is not null)
        {
            lock (sync)
                items = Interlocked.Exchange(ref _items, null);
        }
        else
        {
            items = Interlocked.Exchange(ref _items, null);
        }
        if (items is null) return;
        for (var i = 0; i < items.Length; i++)
            Interlocked.Exchange(ref items[i], null)?.DisposeOwned();
    }
}

public sealed class NativeGpuPipelineLayout : IGpuPipelineLayout
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuPipelineLayout(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuPipelineLayout() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuPipelineLayoutRelease(h);
    }
}

public sealed class NativeGpuBindGroup : IGpuBindGroup
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuBindGroup(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuBindGroup() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuBindGroupRelease(h);
    }
}

public sealed partial class NativeGpuShaderModule : IGpuShaderModule
{
    private static readonly Task<GpuCompilationInfo> EmptyInfoTask = Task.FromResult(GpuCompilationInfo.Empty);

    [GeneratedRegex(@"┌─ [^:\s]*:(\d+):(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex NagaLocationRegex();

    private readonly Task<GpuCompilationInfo> _infoTask;
    private nint _handle;

    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuShaderModule(nint handle, string label, string code, Task<GpuError?> errorTask)
    {
        _handle = handle;
        Label = label;
        if (errorTask.IsCompletedSuccessfully)
        {
            var err = errorTask.Result;
            _infoTask = err is null || string.IsNullOrEmpty(err.Message)
                ? EmptyInfoTask
                : Task.FromResult(new GpuCompilationInfo(ParseNagaMessages(err.Message, code)));
        }
        else
        {
            _infoTask = ResolveCompilationInfoAsync(errorTask, code);
        }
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
                if (rune.Value == '\n') { line++; col = 1; }
                else { col++; }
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
        if (h != 0) wgpuShaderModuleRelease(h);
    }
}

public sealed class NativeGpuComputePipeline : IGpuComputePipeline
{
    private nint _handle;
    private BindGroupLayoutCache _bgls;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuComputePipeline(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuComputePipeline() => ReleaseHandle();

    public IGpuBindGroupLayout GetBindGroupLayout(uint index) =>
        _bgls.GetOrAdd(Handle, index, static (h, i) => wgpuComputePipelineGetBindGroupLayout(h, i));

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        _bgls.DisposeAll();
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuComputePipelineRelease(h);
    }
}

public sealed class NativeGpuRenderPipeline : IGpuRenderPipeline
{
    private nint _handle;
    private BindGroupLayoutCache _bgls;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuRenderPipeline(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuRenderPipeline() => ReleaseHandle();

    public IGpuBindGroupLayout GetBindGroupLayout(uint index) =>
        _bgls.GetOrAdd(Handle, index, static (h, i) => wgpuRenderPipelineGetBindGroupLayout(h, i));

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        _bgls.DisposeAll();
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuRenderPipelineRelease(h);
    }
}

public sealed class NativeGpuQuerySet : IGpuQuerySet
{
    private nint _handle;
    public string Label { get; set; }
    public GpuQueryType Type { get; }
    public uint Count { get; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuQuerySet(nint handle, GpuQueryType type, uint count, string label)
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
        if (h != 0) wgpuQuerySetDestroy(h);
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuQuerySetRelease(h);
    }
}

public sealed class NativeGpuCommandBuffer : IGpuCommandBuffer
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuCommandBuffer(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuCommandBuffer() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuCommandBufferRelease(h);
    }
}

public sealed unsafe class NativeGpuCommandEncoder : INativeGpuCommandEncoder
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuCommandEncoder(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuCommandEncoder() => ReleaseHandle();

    public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor)
    {
        var enc = Handle;
        if (enc == 0) return new NativeGpuRenderPassEncoder(0, descriptor.Label);

        var colorList = descriptor.ColorAttachments;
        var colorCount = colorList.Count;
        Span<WgpuRenderPassColorAttachment> colors = colorCount <= 8
            ? stackalloc WgpuRenderPassColorAttachment[colorCount]
            : new WgpuRenderPassColorAttachment[colorCount];

        for (var i = 0; i < colorCount; i++)
        {
            var c = colorList[i];
            if (c.View is null)
            {
                colors[i] = new WgpuRenderPassColorAttachment { DepthSlice = WgpuConst.DepthSliceUndefined };
                continue;
            }
            var viewH = GpuUnwrap.Unwrap<NativeGpuTextureView>(c.View).Handle;
            var resolveH = c.ResolveTarget is null ? 0 : GpuUnwrap.Unwrap<NativeGpuTextureView>(c.ResolveTarget).Handle;
            if (viewH == 0 || (c.ResolveTarget is not null && resolveH == 0))
                return new NativeGpuRenderPassEncoder(0, descriptor.Label);
            colors[i] = new WgpuRenderPassColorAttachment
            {
                View = viewH,
                DepthSlice = c.DepthSlice ?? WgpuConst.DepthSliceUndefined,
                ResolveTarget = resolveH,
                LoadOp = ToLoadOp(c.LoadOp),
                StoreOp = ToStoreOp(c.StoreOp),
                ClearValue = c.ClearValue is { } cv ? new WgpuColor(cv.R, cv.G, cv.B, cv.A) : default,
            };
        }

        WgpuRenderPassDepthStencilAttachment depthAtt = default;
        WgpuRenderPassDepthStencilAttachment* depthPtr = null;
        if (descriptor.DepthStencilAttachment is { } d)
        {
            var depthViewH = GpuUnwrap.Unwrap<NativeGpuTextureView>(d.View).Handle;
            if (depthViewH == 0)
                return new NativeGpuRenderPassEncoder(0, descriptor.Label);
            depthAtt = new WgpuRenderPassDepthStencilAttachment
            {
                View = depthViewH,
                DepthLoadOp = d.DepthLoadOp is { } dl ? ToLoadOp(dl) : 0u,
                DepthStoreOp = d.DepthStoreOp is { } ds ? ToStoreOp(ds) : 0u,
                DepthClearValue = d.DepthClearValue ?? float.NaN,
                DepthReadOnly = d.DepthReadOnly ? 1u : 0u,
                StencilLoadOp = d.StencilLoadOp is { } sl ? ToLoadOp(sl) : 0u,
                StencilStoreOp = d.StencilStoreOp is { } ss ? ToStoreOp(ss) : 0u,
                StencilClearValue = d.StencilClearValue,
                StencilReadOnly = d.StencilReadOnly ? 1u : 0u,
            };
            depthPtr = &depthAtt;
        }

        WgpuPassTimestampWrites ts = default;
        WgpuPassTimestampWrites* tsPtr = null;
        if (descriptor.TimestampWrites is { } tw)
        {
            var qsH = GpuUnwrap.Unwrap<NativeGpuQuerySet>(tw.QuerySet).Handle;
            if (qsH == 0)
                return new NativeGpuRenderPassEncoder(0, descriptor.Label);
            ts = new WgpuPassTimestampWrites
            {
                QuerySet = qsH,
                BeginningOfPassWriteIndex = tw.BeginningOfPassWriteIndex ?? WgpuConst.QuerySetIndexUndefined,
                EndOfPassWriteIndex = tw.EndOfPassWriteIndex ?? WgpuConst.QuerySetIndexUndefined,
            };
            tsPtr = &ts;
        }

        var occH = descriptor.OcclusionQuerySet is null
            ? 0
            : GpuUnwrap.Unwrap<NativeGpuQuerySet>(descriptor.OcclusionQuerySet).Handle;
        if (descriptor.OcclusionQuerySet is not null && occH == 0)
            return new NativeGpuRenderPassEncoder(0, descriptor.Label);

        using var lbl = new Utf8Text(descriptor.Label, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
        fixed (WgpuRenderPassColorAttachment* cp = colors)
        {
            var desc = new WgpuRenderPassDescriptor
            {
                Label = lbl.AsView(lp, nullIfEmpty: true),
                ColorAttachmentCount = (nuint)colorCount,
                ColorAttachments = colorCount > 0 ? cp : null,
                DepthStencilAttachment = depthPtr,
                OcclusionQuerySet = occH,
                TimestampWrites = tsPtr,
            };
            return new NativeGpuRenderPassEncoder(wgpuCommandEncoderBeginRenderPass(enc, &desc), descriptor.Label);
        }
    }

    public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var enc = Handle;
        if (enc == 0)
            return new NativeGpuComputePassEncoder(0, label);
        WgpuPassTimestampWrites ts = default;
        WgpuPassTimestampWrites* tsPtr = null;
        if (descriptor?.TimestampWrites is { } tw)
        {
            var qsH = GpuUnwrap.Unwrap<NativeGpuQuerySet>(tw.QuerySet).Handle;
            if (qsH == 0)
                return new NativeGpuComputePassEncoder(0, label);
            ts = new WgpuPassTimestampWrites
            {
                QuerySet = qsH,
                BeginningOfPassWriteIndex = tw.BeginningOfPassWriteIndex ?? WgpuConst.QuerySetIndexUndefined,
                EndOfPassWriteIndex = tw.EndOfPassWriteIndex ?? WgpuConst.QuerySetIndexUndefined,
            };
            tsPtr = &ts;
        }
        using var lbl = new Utf8Text(label, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
        {
            var desc = new WgpuComputePassDescriptor
            {
                Label = lbl.AsView(lp),
                TimestampWrites = tsPtr,
            };
            return new NativeGpuComputePassEncoder(wgpuCommandEncoderBeginComputePass(enc, &desc), label);
        }
    }

    public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size)
    {
        var enc = Handle;
        if (enc == 0) return;
        var srcH = GpuUnwrap.Unwrap<NativeGpuBuffer>(source).Handle;
        var dstH = GpuUnwrap.Unwrap<NativeGpuBuffer>(destination).Handle;
        if (srcH == 0 || dstH == 0) return;
        wgpuCommandEncoderCopyBufferToBuffer(enc, srcH, sourceOffset, dstH, destinationOffset, size);
    }

    public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
    {
        var enc = Handle;
        if (enc == 0) return;
        var src = new WgpuTexelCopyBufferInfo
        {
            Layout = NativeGpuQueue.MapCopyLayout(source.Offset, source.BytesPerRow, source.RowsPerImage),
            Buffer = GpuUnwrap.Unwrap<NativeGpuBuffer>(source.Buffer).Handle,
        };
        var dst = NativeGpuQueue.MapCopyTexture(destination);
        if (src.Buffer == 0 || dst.Texture == 0) return;
        var ext = new WgpuExtent3D(copySize.Width, copySize.Height, copySize.DepthOrArrayLayers);
        wgpuCommandEncoderCopyBufferToTexture(enc, &src, &dst, &ext);
    }

    public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize)
    {
        var enc = Handle;
        if (enc == 0) return;
        var src = NativeGpuQueue.MapCopyTexture(source);
        var dst = new WgpuTexelCopyBufferInfo
        {
            Layout = NativeGpuQueue.MapCopyLayout(destination.Offset, destination.BytesPerRow, destination.RowsPerImage),
            Buffer = GpuUnwrap.Unwrap<NativeGpuBuffer>(destination.Buffer).Handle,
        };
        if (src.Texture == 0 || dst.Buffer == 0) return;
        var ext = new WgpuExtent3D(copySize.Width, copySize.Height, copySize.DepthOrArrayLayers);
        wgpuCommandEncoderCopyTextureToBuffer(enc, &src, &dst, &ext);
    }

    public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
    {
        var enc = Handle;
        if (enc == 0) return;
        var src = NativeGpuQueue.MapCopyTexture(source);
        var dst = NativeGpuQueue.MapCopyTexture(destination);
        if (src.Texture == 0 || dst.Texture == 0) return;
        var ext = new WgpuExtent3D(copySize.Width, copySize.Height, copySize.DepthOrArrayLayers);
        wgpuCommandEncoderCopyTextureToTexture(enc, &src, &dst, &ext);
    }

    public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
    {
        var enc = Handle;
        if (enc == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle;
        if (bufH == 0) return;
        wgpuCommandEncoderClearBuffer(enc, bufH, offset, size ?? WgpuConst.WholeSize);
    }

    public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset)
    {
        var enc = Handle;
        if (enc == 0) return;
        var qsH = GpuUnwrap.Unwrap<NativeGpuQuerySet>(querySet).Handle;
        var dstH = GpuUnwrap.Unwrap<NativeGpuBuffer>(destination).Handle;
        if (qsH == 0 || dstH == 0) return;
        wgpuCommandEncoderResolveQuerySet(enc, qsH, firstQuery, queryCount, dstH, destinationOffset);
    }

    public void TransitionTextures(ReadOnlySpan<IGpuTexture> reads, ReadOnlySpan<IGpuTexture> writes)
    {
        var enc = Handle;
        if (enc == 0) return;
        Span<nint> rBuf = reads.Length <= 16 ? stackalloc nint[reads.Length] : new nint[reads.Length];
        var rCount = 0;
        for (var i = 0; i < reads.Length; i++)
        {
            var th = GpuUnwrap.Unwrap<NativeGpuTexture>(reads[i]).Handle;
            if (th != 0) rBuf[rCount++] = th;
        }
        Span<nint> wBuf = writes.Length <= 16 ? stackalloc nint[writes.Length] : new nint[writes.Length];
        var wCount = 0;
        for (var i = 0; i < writes.Length; i++)
        {
            var th = GpuUnwrap.Unwrap<NativeGpuTexture>(writes[i]).Handle;
            if (th != 0) wBuf[wCount++] = th;
        }
        if (rCount == 0 && wCount == 0) return;
        fixed (nint* rp = rBuf)
        fixed (nint* wp = wBuf)
        {
            wgpuCommandEncoderTransitionTextures(
                enc,
                (nuint)rCount,
                rCount > 0 ? rp : null,
                (nuint)wCount,
                wCount > 0 ? wp : null);
        }
    }

    public void PushDebugGroup(string groupLabel)
    {
        var enc = Handle;
        if (enc == 0) return;
        using var lbl = new Utf8Text(groupLabel, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
            wgpuCommandEncoderPushDebugGroup(enc, lbl.AsView(lp));
    }

    public void PopDebugGroup()
    {
        var enc = Handle;
        if (enc != 0) wgpuCommandEncoderPopDebugGroup(enc);
    }

    public void InsertDebugMarker(string markerLabel)
    {
        var enc = Handle;
        if (enc == 0) return;
        using var lbl = new Utf8Text(markerLabel, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
            wgpuCommandEncoderInsertDebugMarker(enc, lbl.AsView(lp));
    }

    public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var enc = Handle;
        if (enc == 0)
            return new NativeGpuCommandBuffer(0, label);
        using var lbl = new Utf8Text(label, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
        {
            var desc = new WgpuCommandBufferDescriptor { Label = lbl.AsView(lp) };
            return new NativeGpuCommandBuffer(wgpuCommandEncoderFinish(enc, &desc), label);
        }
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuCommandEncoderRelease(h);
    }
}

public sealed unsafe class NativeGpuComputePassEncoder : IGpuComputePassEncoder
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuComputePassEncoder(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuComputePassEncoder() => ReleaseHandle();

    public void SetPipeline(IGpuComputePipeline pipeline)
    {
        var pass = Handle;
        if (pass == 0) return;
        var pipeH = GpuUnwrap.Unwrap<NativeGpuComputePipeline>(pipeline).Handle;
        if (pipeH != 0) wgpuComputePassEncoderSetPipeline(pass, pipeH);
    }

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        var pass = Handle;
        if (pass == 0) return;
        var bgH = GpuUnwrap.Unwrap<NativeGpuBindGroup>(bindGroup).Handle;
        if (bgH == 0) return;
        fixed (uint* p = dynamicOffsets)
            wgpuComputePassEncoderSetBindGroup(pass, index, bgH, (nuint)dynamicOffsets.Length, dynamicOffsets.Length > 0 ? p : null);
    }

    public void DispatchWorkgroups(uint workgroupCountX, uint workgroupCountY = 1, uint workgroupCountZ = 1)
    {
        var pass = Handle;
        if (pass != 0) wgpuComputePassEncoderDispatchWorkgroups(pass, workgroupCountX, workgroupCountY, workgroupCountZ);
    }

    public void DispatchWorkgroupsIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
    {
        var pass = Handle;
        if (pass == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle;
        if (bufH != 0) wgpuComputePassEncoderDispatchWorkgroupsIndirect(pass, bufH, indirectOffset);
    }

    public void End()
    {
        var pass = Handle;
        if (pass != 0) wgpuComputePassEncoderEnd(pass);
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuComputePassEncoderRelease(h);
    }
}

public sealed unsafe class NativeGpuRenderPassEncoder : IGpuRenderPassEncoder
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuRenderPassEncoder(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuRenderPassEncoder() => ReleaseHandle();

    public void SetPipeline(IGpuRenderPipeline pipeline)
    {
        var pass = Handle;
        if (pass == 0) return;
        var pipeH = GpuUnwrap.Unwrap<NativeGpuRenderPipeline>(pipeline).Handle;
        if (pipeH != 0) wgpuRenderPassEncoderSetPipeline(pass, pipeH);
    }

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        var pass = Handle;
        if (pass == 0) return;
        var bgH = GpuUnwrap.Unwrap<NativeGpuBindGroup>(bindGroup).Handle;
        if (bgH == 0) return;
        fixed (uint* p = dynamicOffsets)
            wgpuRenderPassEncoderSetBindGroup(pass, index, bgH, (nuint)dynamicOffsets.Length, dynamicOffsets.Length > 0 ? p : null);
    }

    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
    {
        var pass = Handle;
        if (pass == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle;
        if (bufH != 0) wgpuRenderPassEncoderSetVertexBuffer(pass, slot, bufH, offset, size ?? WgpuConst.WholeSize);
    }

    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null)
    {
        var pass = Handle;
        if (pass == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle;
        if (bufH != 0) wgpuRenderPassEncoderSetIndexBuffer(pass, bufH, ToIndexFormat(indexFormat), offset, size ?? WgpuConst.WholeSize);
    }

    public void SetViewport(float x, float y, float width, float height, float minDepth, float maxDepth)
    {
        var pass = Handle;
        if (pass != 0) wgpuRenderPassEncoderSetViewport(pass, x, y, width, height, minDepth, maxDepth);
    }

    public void SetScissorRect(uint x, uint y, uint width, uint height)
    {
        var pass = Handle;
        if (pass != 0) wgpuRenderPassEncoderSetScissorRect(pass, x, y, width, height);
    }

    public void SetBlendConstant(GpuColor color)
    {
        var pass = Handle;
        if (pass == 0) return;
        var c = new WgpuColor(color.R, color.G, color.B, color.A);
        wgpuRenderPassEncoderSetBlendConstant(pass, &c);
    }

    public void SetStencilReference(uint reference)
    {
        var pass = Handle;
        if (pass != 0) wgpuRenderPassEncoderSetStencilReference(pass, reference);
    }

    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0)
    {
        var pass = Handle;
        if (pass != 0) wgpuRenderPassEncoderDraw(pass, vertexCount, instanceCount, firstVertex, firstInstance);
    }

    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0)
    {
        var pass = Handle;
        if (pass != 0) wgpuRenderPassEncoderDrawIndexed(pass, indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
    }

    public void DrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
    {
        var pass = Handle;
        if (pass == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle;
        if (bufH != 0) wgpuRenderPassEncoderDrawIndirect(pass, bufH, indirectOffset);
    }

    public void DrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
    {
        var pass = Handle;
        if (pass == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle;
        if (bufH != 0) wgpuRenderPassEncoderDrawIndexedIndirect(pass, bufH, indirectOffset);
    }

    public void MultiDrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0)
    {
        var pass = Handle;
        if (pass == 0) return;
        var buf = GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle;
        if (buf == 0) return;
        if (drawCountBuffer is not null)
        {
            var cnt = GpuUnwrap.Unwrap<NativeGpuBuffer>(drawCountBuffer).Handle;
            if (cnt != 0) wgpuRenderPassEncoderMultiDrawIndirectCount(pass, buf, indirectOffset, cnt, drawCountBufferOffset, maxDrawCount);
        }
        else
        {
            wgpuRenderPassEncoderMultiDrawIndirect(pass, buf, indirectOffset, maxDrawCount);
        }
    }

    public void MultiDrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0)
    {
        var pass = Handle;
        if (pass == 0) return;
        var buf = GpuUnwrap.Unwrap<NativeGpuBuffer>(indirectBuffer).Handle;
        if (buf == 0) return;
        if (drawCountBuffer is not null)
        {
            var cnt = GpuUnwrap.Unwrap<NativeGpuBuffer>(drawCountBuffer).Handle;
            if (cnt != 0) wgpuRenderPassEncoderMultiDrawIndexedIndirectCount(pass, buf, indirectOffset, cnt, drawCountBufferOffset, maxDrawCount);
        }
        else
        {
            wgpuRenderPassEncoderMultiDrawIndexedIndirect(pass, buf, indirectOffset, maxDrawCount);
        }
    }

    public void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> bundles)
    {
        var pass = Handle;
        if (pass == 0 || bundles.IsEmpty) return;
        Span<nint> buf = bundles.Length <= 16 ? stackalloc nint[bundles.Length] : new nint[bundles.Length];
        var valid = 0;
        for (var i = 0; i < bundles.Length; i++)
        {
            var bh = GpuUnwrap.Unwrap<NativeGpuRenderBundle>(bundles[i]).Handle;
            if (bh != 0) buf[valid++] = bh;
        }
        if (valid == 0) return;
        fixed (nint* p = buf)
            wgpuRenderPassEncoderExecuteBundles(pass, (nuint)valid, p);
    }

    public void BeginOcclusionQuery(uint queryIndex)
    {
        var pass = Handle;
        if (pass != 0) wgpuRenderPassEncoderBeginOcclusionQuery(pass, queryIndex);
    }

    public void EndOcclusionQuery()
    {
        var pass = Handle;
        if (pass != 0) wgpuRenderPassEncoderEndOcclusionQuery(pass);
    }

    public void End()
    {
        var pass = Handle;
        if (pass != 0) wgpuRenderPassEncoderEnd(pass);
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuRenderPassEncoderRelease(h);
    }
}

public sealed unsafe class NativeGpuRenderBundleEncoder : IGpuRenderBundleEncoder
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuRenderBundleEncoder(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuRenderBundleEncoder() => ReleaseHandle();

    public void SetPipeline(IGpuRenderPipeline pipeline)
    {
        var rbe = Handle;
        if (rbe == 0) return;
        var pipeH = GpuUnwrap.Unwrap<NativeGpuRenderPipeline>(pipeline).Handle;
        if (pipeH != 0) wgpuRenderBundleEncoderSetPipeline(rbe, pipeH);
    }

    public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default)
    {
        var rbe = Handle;
        if (rbe == 0) return;
        var bgH = GpuUnwrap.Unwrap<NativeGpuBindGroup>(bindGroup).Handle;
        if (bgH == 0) return;
        fixed (uint* p = dynamicOffsets)
            wgpuRenderBundleEncoderSetBindGroup(rbe, index, bgH, (nuint)dynamicOffsets.Length, dynamicOffsets.Length > 0 ? p : null);
    }

    public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
    {
        var rbe = Handle;
        if (rbe == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle;
        if (bufH != 0) wgpuRenderBundleEncoderSetVertexBuffer(rbe, slot, bufH, offset, size ?? WgpuConst.WholeSize);
    }

    public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null)
    {
        var rbe = Handle;
        if (rbe == 0) return;
        var bufH = GpuUnwrap.Unwrap<NativeGpuBuffer>(buffer).Handle;
        if (bufH != 0) wgpuRenderBundleEncoderSetIndexBuffer(rbe, bufH, ToIndexFormat(indexFormat), offset, size ?? WgpuConst.WholeSize);
    }

    public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0)
    {
        var rbe = Handle;
        if (rbe != 0) wgpuRenderBundleEncoderDraw(rbe, vertexCount, instanceCount, firstVertex, firstInstance);
    }

    public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0)
    {
        var rbe = Handle;
        if (rbe != 0) wgpuRenderBundleEncoderDrawIndexed(rbe, indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
    }

    public IGpuRenderBundle Finish(GpuRenderBundleDescriptor? descriptor = null)
    {
        var label = descriptor?.Label ?? string.Empty;
        var rbe = Handle;
        if (rbe == 0)
            return new NativeGpuRenderBundle(0, label);
        using var lbl = new Utf8Text(label, stackalloc byte[128]);
        fixed (byte* lp = lbl.Bytes)
        {
            var desc = new WgpuRenderBundleDescriptor { Label = lbl.AsView(lp) };
            return new NativeGpuRenderBundle(wgpuRenderBundleEncoderFinish(rbe, &desc), label);
        }
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuRenderBundleEncoderRelease(h);
    }
}

public sealed class NativeGpuRenderBundle : IGpuRenderBundle
{
    private nint _handle;
    public string Label { get; set; }
    internal nint Handle => Volatile.Read(ref _handle);

    internal NativeGpuRenderBundle(nint handle, string label) { _handle = handle; Label = label; }
    ~NativeGpuRenderBundle() => ReleaseHandle();

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }
    private void ReleaseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) wgpuRenderBundleRelease(h);
    }
}

public sealed unsafe class NativeCanvasContext : IGpuCanvasContext
{
    private readonly List<NativeGpuTextureView> _frameViews = [];
    private nint _surface;
    private nint _surfaceDevice;
    private NativeGpuDevice? _surfaceDeviceOwner;
    private nint _currentTexHandle;
    private uint[] _viewFormats = [];
    private WgpuSurfaceConfiguration _surfaceConfig;
    private bool _configured;
    private bool _needsReconfigure;
    private NativeGpuDevice? _device;
    private GpuCanvasConfiguration? _config;
    private NativeGpuTexture? _currentTexture;

    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public GpuTextureFormat Format { get; private set; }
    public GpuTextureUsage Usage { get; private set; }

    internal NativeCanvasContext(nint surface) => _surface = surface;

    ~NativeCanvasContext() => ReleaseHandle();

    public void Configure(GpuCanvasConfiguration configuration)
    {
        ReleaseCurrentFrame();
        var surf = Volatile.Read(ref _surface);
        if (surf == 0)
            throw new ObjectDisposedException(nameof(NativeCanvasContext));
        if (configuration.Width == 0 || configuration.Height == 0)
            throw new GpuException("configure: width and height must be non-zero");

        var dev = GpuUnwrap.Unwrap<NativeGpuDevice>(configuration.Device);
        var adapter = dev.AdapterHandle;
        var devHandle = dev.Handle;
        if (adapter == 0 || devHandle == 0)
            throw new GpuException("configure: invalid device");

        WgpuSurfaceCapabilities caps = default;
        if (wgpuSurfaceGetCapabilities(surf, adapter, &caps) != WgpuStatus.Success)
            throw new GpuException("configure: failed to query surface capabilities");

        uint mode;
        uint alphaMode;
        var usage = (ulong)configuration.Usage;
        try
        {
            var reqMode = ToPresentMode(configuration.PresentMode);
            var modes = new ReadOnlySpan<uint>(caps.PresentModes, checked((int)caps.PresentModeCount));
            mode = modes.Contains(reqMode) ? reqMode
                : modes.Contains(WgpuPresentMode.Fifo) ? WgpuPresentMode.Fifo
                : modes.Length > 0 ? modes[0] : WgpuPresentMode.Fifo;

            var alphas = new ReadOnlySpan<uint>(caps.AlphaModes, checked((int)caps.AlphaModeCount));
            alphaMode = alphas.Contains(WgpuCompositeAlphaMode.Opaque) ? WgpuCompositeAlphaMode.Opaque
                : alphas.Length > 0 ? alphas[0] : WgpuCompositeAlphaMode.Auto;

            if (caps.Usages != 0)
                usage &= caps.Usages;
        }
        finally
        {
            wgpuSurfaceCapabilitiesFreeMembers(caps);
        }

        if (configuration.ViewFormats is { Count: > 0 } vf)
        {
            _viewFormats = new uint[vf.Count];
            for (var i = 0; i < vf.Count; i++)
                _viewFormats[i] = ToTextureFormat(vf[i]);
        }
        else
        {
            _viewFormats = [];
        }

        ReleaseSurfaceTextureHandle();
        if (devHandle != _surfaceDevice)
        {
            if (!dev.TryAddCallbackRef())
                throw new GpuException("configure: device has been disposed");
            wgpuDeviceAddRef(devHandle);
            var prevHandle = _surfaceDevice;
            var prevOwner = _surfaceDeviceOwner;
            _surfaceDevice = devHandle;
            _surfaceDeviceOwner = dev;
            if (prevHandle != 0) wgpuDeviceRelease(prevHandle);
            prevOwner?.ReleaseCallbackRef();
        }

        _surfaceConfig = new WgpuSurfaceConfiguration
        {
            Device = _surfaceDevice,
            Format = ToTextureFormat(configuration.Format),
            Usage = usage,
            Width = configuration.Width,
            Height = configuration.Height,
            AlphaMode = alphaMode,
            PresentMode = mode,
        };
        _configured = true;
        _needsReconfigure = false;
        ApplySurfaceConfig(surf);

        _device = dev;
        Width = configuration.Width;
        Height = configuration.Height;
        Format = configuration.Format;
        Usage = configuration.Usage;
        _config = configuration with
        {
            ViewFormats = configuration.ViewFormats is { } srcVf ? [.. srcVf] : [],
        };
    }

    public void Unconfigure()
    {
        ReleaseCurrentFrame();
        UnconfigureNative(Volatile.Read(ref _surface));
        _config = null;
        _device = null;
    }

    public GpuCanvasConfiguration? GetConfiguration() => _config;

    internal static GpuSurfaceAcquireStatus ClassifyAcquireStatus(uint rawStatus, NativeGpuDevice device)
    {
        if (rawStatus is WgpuSurfaceGetCurrentTextureStatus.SuccessOptimal or WgpuSurfaceGetCurrentTextureStatus.SuccessSuboptimal)
            return ClassifyAcquireStatus(rawStatus, deviceLost: false);
        device.DrainEvents();
        return ClassifyAcquireStatus(rawStatus, device.Lost.IsCompleted || device.IsDestroyed);
    }

    // shortcut: wgpu-native.patch maps all Err(cause) to Lost (5) without distinguishing OOM, refine once wgpu-native is patched and rebuilt.
    internal static GpuSurfaceAcquireStatus ClassifyAcquireStatus(uint rawStatus, bool deviceLost) =>
        rawStatus switch
        {
            WgpuSurfaceGetCurrentTextureStatus.SuccessOptimal => GpuSurfaceAcquireStatus.SuccessOptimal,
            WgpuSurfaceGetCurrentTextureStatus.SuccessSuboptimal => GpuSurfaceAcquireStatus.SuccessSuboptimal,
            // Native surface errors map device loss to Lost; escalate once the device is known lost.
            _ when deviceLost => GpuSurfaceAcquireStatus.DeviceLost,
            WgpuSurfaceGetCurrentTextureStatus.Timeout => GpuSurfaceAcquireStatus.Timeout,
            WgpuSurfaceGetCurrentTextureStatus.Outdated => GpuSurfaceAcquireStatus.Outdated,
            WgpuSurfaceGetCurrentTextureStatus.Lost => GpuSurfaceAcquireStatus.Lost,
            WgpuSurfaceGetCurrentTextureStatus.Error => GpuSurfaceAcquireStatus.Error,
            WgpuSurfaceGetCurrentTextureStatus.Occluded => GpuSurfaceAcquireStatus.Occluded,
            _ => GpuSurfaceAcquireStatus.Unknown,
        };

    public IGpuTexture GetCurrentTexture()
    {
        if (_device is null || !_configured)
            throw new InvalidOperationException("getCurrentTexture: context is not configured");
        var surf = Volatile.Read(ref _surface);
        if (surf == 0)
            throw new GpuException("getCurrentTexture: surface has been destroyed");

        if (_currentTexHandle != 0 && _currentTexture is not null)
            return _currentTexture;

        if (_currentTexHandle == 0)
        {
            if (_needsReconfigure)
            {
                ApplySurfaceConfig(surf);
                _needsReconfigure = false;
            }
            WgpuSurfaceTexture acquired = default;
            var status = GpuSurfaceAcquireStatus.Unknown;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                acquired = default;
                wgpuSurfaceGetCurrentTexture(surf, &acquired);
                status = ClassifyAcquireStatus(acquired.Status, _device);
                if (status == GpuSurfaceAcquireStatus.SuccessOptimal)
                    break;
                if (status == GpuSurfaceAcquireStatus.SuccessSuboptimal)
                {
                    _needsReconfigure = true;
                    break;
                }
                if (acquired.Texture != 0)
                {
                    wgpuTextureRelease(acquired.Texture);
                    acquired.Texture = 0;
                }
                // Keep one same-size retry here for standalone IGpuCanvasContext callers outside DesktopWindow.
                if (attempt == 0 && status is GpuSurfaceAcquireStatus.Outdated or GpuSurfaceAcquireStatus.Lost)
                {
                    ApplySurfaceConfig(surf);
                    continue;
                }
                break;
            }
            if (status is not (GpuSurfaceAcquireStatus.SuccessOptimal or GpuSurfaceAcquireStatus.SuccessSuboptimal) || acquired.Texture == 0)
                throw new GpuSurfaceException(status, acquired.Status);
            _currentTexHandle = acquired.Texture;
        }

        var tex = new NativeGpuTexture(
            _currentTexHandle,
            new GpuTextureDescriptor
            {
                Label = "surface-current-texture",
                Size = new GpuExtent3D(wgpuTextureGetWidth(_currentTexHandle), wgpuTextureGetHeight(_currentTexHandle), 1),
                Format = FromTextureFormat(wgpuTextureGetFormat(_currentTexHandle)),
                Usage = (GpuTextureUsage)wgpuTextureGetUsage(_currentTexHandle),
            },
            owned: false,
            ephemeralViews: _frameViews);
        _currentTexture = tex;
        return tex;
    }

    public void Present()
    {
        var surf = Volatile.Read(ref _surface);
        if (surf != 0 && Volatile.Read(ref _currentTexHandle) != 0)
            wgpuSurfacePresent(surf);
        ReleaseSurfaceTextureHandle();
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

    private void ApplySurfaceConfig(nint surf)
    {
        fixed (uint* vfp = _viewFormats)
        {
            var cfg = _surfaceConfig;
            cfg.ViewFormatCount = (nuint)_viewFormats.Length;
            cfg.ViewFormats = _viewFormats.Length > 0 ? vfp : null;
            wgpuSurfaceConfigure(surf, &cfg);
        }
    }

    private void ReleaseSurfaceTextureHandle()
    {
        var t = Interlocked.Exchange(ref _currentTexHandle, 0);
        if (t != 0) wgpuTextureRelease(t);
    }

    private void ReleaseCurrentFrame()
    {
        _currentTexture?.DetachSwapchain();
        _currentTexture = null;
        for (var i = 0; i < _frameViews.Count; i++)
            _frameViews[i].DisposeOwned();
        _frameViews.Clear();
    }

    private void UnconfigureNative(nint surf)
    {
        ReleaseSurfaceTextureHandle();
        if (_configured && surf != 0)
            wgpuSurfaceUnconfigure(surf);
        _configured = false;
        _needsReconfigure = false;
        var d = Interlocked.Exchange(ref _surfaceDevice, 0);
        var owner = Interlocked.Exchange(ref _surfaceDeviceOwner, null);
        if (d != 0) wgpuDeviceRelease(d);
        owner?.ReleaseCallbackRef();
        _surfaceConfig.Device = 0;
    }

    private void ReleaseHandle()
    {
        var surf = Interlocked.Exchange(ref _surface, 0);
        UnconfigureNative(surf);
        if (surf != 0)
            wgpuSurfaceRelease(surf);
    }
}
