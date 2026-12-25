namespace Icicle.Gpu;

public enum CapabilityTier
{
    T0 = 0,
    T1 = 1,
    T2 = 2,
}

public sealed record GpuSessionOptions
{
    /// <summary>Forces a lower tier than the adapter supports so lower-tier paths run on capable hardware.</summary>
    public CapabilityTier? Tier { get; init; }
    /// <summary>1-based session generation counter, incremented on device loss recovery.</summary>
    public int Generation { get; init; } = 1;
    /// <summary>Exception thrown by readbacks when the device is lost before mapping completes.</summary>
    public Func<Exception>? LostError { get; init; }
    /// <summary>Optional adapter request options when creating an owned device.</summary>
    public GpuRequestAdapterOptions? AdapterOptions { get; init; }
}

/// <summary>
/// Names the one object a <see cref="GpuSession"/> makes from <typeparamref name="TArgs"/> on first use and shares until it
/// is disposed. Two keys are two objects, even of the same type, so a key belongs in a static field.
/// </summary>
public class SharedKey<T, TArgs>(Func<GpuSession, TArgs, T> create) where T : class, IDisposable
{
    internal Func<GpuSession, TArgs, T> Create { get; } = create;
}

/// <summary>A <see cref="SharedKey{T, TArgs}"/> whose object is made from the session alone.</summary>
public sealed class SharedKey<T>(Func<GpuSession, T> create) : SharedKey<T, ValueTuple>((session, _) => create(session))
    where T : class, IDisposable;

public readonly record struct ResourceStats(int Buffers, ulong BufferBytes, int Textures, ulong TextureBytes);

/// <summary>
/// Manages one WebGPU device lifecycle (either owned or borrowed), fixed capability tier,
/// async pipeline cache, live buffer/texture accounting, the lifetime of objects shared by the
/// session (<see cref="Shared{T, TArgs}"/>) or derived from one of its resources (<see cref="DisposeWith(IGpuTexture, IDisposable)"/>),
/// and readback helpers.
/// </summary>
public sealed class GpuSession : IDisposable
{
    private const int MaxLoggedUncapturedErrors = 16;
    private const ulong DefaultMaxStorageBufferBindingSize = 134_217_728UL;
    private const ulong DefaultMaxBufferSize = 268_435_456UL;
    private const string IndirectFirstInstanceFeature = "indirect-first-instance";
    private static readonly string[] MultiDrawFeatures =
    [
        "multi-draw-indirect",
        "chromium-experimental-multi-draw-indirect",
    ];

    private readonly bool _borrowed;
    private readonly Func<Exception>? _lostError;
    private readonly Lock _trackLock = new();
    private readonly HashSet<TrackedBuffer> _buffers = [];
    private readonly HashSet<TrackedTexture> _textures = [];
    private readonly List<Action> _onDispose = [];
    private readonly Dictionary<object, object> _shared = [];
    private readonly IGpuAdapter? _ownedAdapter;
    private int _uncapturedErrorCount;
    private bool _disposed;

    public IGpuDevice Device { get; }
    public CapabilityTier Tier { get; }
    public int Generation { get; }
    public bool IsDisposed { get { lock (_trackLock) return _disposed; } }
    public IReadOnlySet<string> Features => Device.Features;
    public GpuLimits Limits => Device.Limits;
    public PipelineCache Pipelines { get; }

    private GpuSession(
        IGpuDevice device,
        IGpuAdapter? ownedAdapter,
        CapabilityTier tier,
        int generation,
        bool borrowed,
        Func<Exception>? lostError)
    {
        Device = device;
        _ownedAdapter = ownedAdapter;
        Tier = tier;
        Generation = generation;
        _borrowed = borrowed;
        _lostError = lostError;
        Pipelines = new PipelineCache(device);
        Device.UncapturedError += OnUncapturedError;
    }

    /// <summary>Requests adapter buffer limits above WebGPU baseline defaults; returns null when baseline suffices or limits are unset.</summary>
    public static IReadOnlyDictionary<string, ulong>? BuildRequiredLimits(IGpuAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        var limits = adapter.Limits;
        Dictionary<string, ulong>? required = null;
        var hasMaxBuffer = limits.MaxBufferSize < ulong.MaxValue;
        var maxBuffer = hasMaxBuffer ? limits.MaxBufferSize : 0UL;
        if (maxBuffer > DefaultMaxBufferSize)
        {
            required ??= new Dictionary<string, ulong>(2, StringComparer.Ordinal);
            required["maxBufferSize"] = maxBuffer;
        }
        var effectiveMaxBuffer = hasMaxBuffer ? maxBuffer : DefaultMaxBufferSize;
        var maxStorage = limits.MaxStorageBufferBindingSize < ulong.MaxValue
            ? Math.Min(limits.MaxStorageBufferBindingSize, effectiveMaxBuffer)
            : 0UL;
        if (maxStorage > DefaultMaxStorageBufferBindingSize)
        {
            required ??= new Dictionary<string, ulong>(2, StringComparer.Ordinal);
            required["maxStorageBufferBindingSize"] = maxStorage;
        }
        return required;
    }

    public static CapabilityTier DetectTier(IReadOnlySet<string> features)
    {
        if (!features.Contains(IndirectFirstInstanceFeature))
            return CapabilityTier.T0;
        for (var i = 0; i < MultiDrawFeatures.Length; i++)
        {
            if (features.Contains(MultiDrawFeatures[i]))
                return CapabilityTier.T2;
        }
        return CapabilityTier.T1;
    }

    public static async Task<GpuSession> CreateAsync(IGpu gpu, GpuSessionOptions? options = null)
    {
        var opts = options ?? new GpuSessionOptions();
        var adapter = await gpu.RequestAdapterAsync(opts.AdapterOptions).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No WebGPU adapter is available");

        try
        {
            var supported = DetectTier(adapter.Features);
            var tier = opts.Tier ?? supported;
            if (tier > supported)
            {
                throw new InvalidOperationException(
                    $"The adapter supports at most {supported}, so {tier} cannot be forced");
            }

            var excluded = FeaturesAbove(tier);
            var required = new List<string>(adapter.Features.Count);
            foreach (var f in adapter.Features)
            {
                if (!excluded.Contains(f))
                    required.Add(f);
            }

            var device = await adapter.RequestDeviceAsync(new GpuDeviceDescriptor
            {
                RequiredFeatures = required,
                RequiredLimits = BuildRequiredLimits(adapter),
            }).ConfigureAwait(false);
            return new GpuSession(device, adapter, tier, opts.Generation, borrowed: false, opts.LostError);
        }
        catch
        {
            adapter.Dispose();
            throw;
        }
    }

    public static GpuSession CreateBorrowed(IGpuDevice device, GpuSessionOptions? options = null)
    {
        var opts = options ?? new GpuSessionOptions();
        var supported = DetectTier(device.Features);
        var tier = opts.Tier ?? supported;
        if (tier != supported)
        {
            throw new InvalidOperationException(
                $"A borrowed device's tier is the Host's to choose, so {tier} cannot be forced");
        }
        return new GpuSession(device, ownedAdapter: null, tier, opts.Generation, borrowed: true, opts.LostError);
    }

    public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) =>
        Track(Device.CreateBuffer(descriptor));

    public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) =>
        Track(Device.CreateTexture(descriptor));

    public IGpuBuffer Track(IGpuBuffer buffer)
    {
        var tracked = new TrackedBuffer(buffer, this);
        lock (_trackLock) _buffers.Add(tracked);
        return tracked;
    }

    public IGpuTexture Track(IGpuTexture texture)
    {
        var tracked = new TrackedTexture(texture, this);
        lock (_trackLock) _textures.Add(tracked);
        return tracked;
    }

    /// <summary>Whether <paramref name="texture"/> came from this session and is neither destroyed nor disposed.</summary>
    public bool IsLive(IGpuTexture texture)
    {
        lock (_trackLock) return texture is TrackedTexture tracked && _textures.Contains(tracked);
    }

    public ResourceStats Stats()
    {
        lock (_trackLock)
        {
            ulong bytes = 0;
            foreach (var b in _buffers)
                bytes += b.Size;
            ulong textureBytes = 0;
            foreach (var t in _textures)
                textureBytes += TextureBytes(t);
            return new ResourceStats(_buffers.Count, bytes, _textures.Count, textureBytes);
        }
    }

    /// <summary>Estimated storage of every mip, layer and sample of <paramref name="texture"/>; drivers may pad or compress it differently.</summary>
    public static ulong TextureBytes(IGpuTexture texture)
    {
        var (blockW, blockH, blockBytes) = texture.Format.BlockFootprint();
        var volume = texture.Dimension == GpuTextureDimension.D3;
        var layers = volume ? 1u : Math.Max(1u, texture.DepthOrArrayLayers);
        ulong total = 0;
        for (var mip = 0; mip < Math.Max(1u, texture.MipLevelCount); mip++)
        {
            var w = Math.Max(1u, texture.Width >> mip);
            var h = Math.Max(1u, texture.Height >> mip);
            var d = volume ? Math.Max(1u, texture.DepthOrArrayLayers >> mip) : 1u;
            total += (ulong)((w + blockW - 1) / blockW) * ((h + blockH - 1) / blockH) * d * blockBytes;
        }
        return total * layers * Math.Max(1u, texture.SampleCount);
    }

    public Task<byte[]> ReadBufferAsync(IGpuBuffer source, ulong offset = 0, ulong? size = null)
    {
        var byteCount = size ?? (source.Size - offset);
        return ReadBackAsync(source.Label, byteCount, (encoder, staging) =>
            encoder.CopyBufferToBuffer(source, offset, staging, 0, byteCount));
    }

    public async Task<byte[]> ReadTextureAsync(IGpuTexture source, GpuTextureRegion? region = null)
    {
        var texel = source.Format.TexelByteSize();
        if (texel is null)
        {
            throw new InvalidOperationException(
                $"Texture \"{source.Label}\" cannot be read back: no texel size is known for format {source.Format.ToWebGpuString()}.");
        }

        var rect = region ?? new GpuTextureRegion(0, 0, source.Width, source.Height);
        var row = checked((int)rect.Width * texel.Value);
        var bytesPerRow = (uint)((row + 255) / 256 * 256);
        var paddedSize = (ulong)bytesPerRow * rect.Height;

        var padded = await ReadBackAsync(source.Label, paddedSize, (encoder, staging) =>
            encoder.CopyTextureToBuffer(
                new GpuTexelCopyTextureInfo { Texture = source, Origin = new GpuOrigin3D(rect.X, rect.Y, 0) },
                new GpuTexelCopyBufferInfo { Buffer = staging, BytesPerRow = bytesPerRow },
                new GpuExtent3D(rect.Width, rect.Height, 1))).ConfigureAwait(false);

        var texels = new byte[checked(row * (int)rect.Height)];
        for (var y = 0; y < (int)rect.Height; y++)
        {
            padded.AsSpan(y * (int)bytesPerRow, row).CopyTo(texels.AsSpan(y * row, row));
        }
        return texels;
    }

    /// <summary>Issues <paramref name="drawCount"/> consecutive non-indexed indirect draws, each 16 bytes.</summary>
    public void MultiDrawIndirect(
        IGpuRenderPassEncoder pass,
        IGpuBuffer indirectBuffer,
        ulong offset,
        uint drawCount)
    {
        if (Tier == CapabilityTier.T2)
        {
            pass.MultiDrawIndirect(indirectBuffer, offset, drawCount);
            return;
        }
        for (uint i = 0; i < drawCount; i++)
        {
            pass.DrawIndirect(indirectBuffer, offset + (ulong)i * 16UL);
        }
    }

    /// <summary>Registers a synchronous cleanup callback executed at the start of <see cref="Dispose"/> before the device is destroyed.</summary>
    public void OnDispose(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var runNow = false;
        lock (_trackLock)
        {
            if (_disposed) runNow = true;
            else _onDispose.Add(callback);
        }
        if (runNow) callback();
    }

    /// <summary>Returns this session's one object of <paramref name="key"/>; see <see cref="Shared{T, TArgs}"/>.</summary>
    public T Shared<T>(SharedKey<T> key) where T : class, IDisposable => Shared(key, default(ValueTuple));

    /// <summary>
    /// Returns this session's one object of <paramref name="key"/>, making it from <paramref name="args"/> the first time.
    /// Throws <see cref="InvalidOperationException"/> when it was made from other arguments.
    /// Concurrent first calls create it once. Session-shared objects are disposed in reverse creation order,
    /// together with <see cref="OnDispose"/> callbacks, before the device goes. Throws
    /// <see cref="ObjectDisposedException"/> once this session is disposed, so a disposed object is never handed out.
    /// </summary>
    public T Shared<T, TArgs>(SharedKey<T, TArgs> key, TArgs args) where T : class, IDisposable
    {
        ArgumentNullException.ThrowIfNull(key);
        SharedSlot<T, TArgs> slot;
        lock (_trackLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_shared.TryGetValue(key, out var found))
                _shared[key] = found = new SharedSlot<T, TArgs>();
            slot = (SharedSlot<T, TArgs>)found;
        }
        lock (slot.Gate)
        {
            if (slot.Value is null)
            {
                slot.Value = key.Create(this, args);
                slot.Args = args;
                // Disposes it at once when this session was disposed meanwhile.
                OnDispose(slot.Value.Dispose);
            }
            else if (!EqualityComparer<TArgs>.Default.Equals(slot.Args, args))
            {
                throw new InvalidOperationException($"This GPU Session already made its shared {typeof(T).Name} from other arguments.");
            }
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return slot.Value;
        }
    }

    /// <summary>
    /// Disposes <paramref name="derived"/> (a view, bind group or similar built on <paramref name="resource"/>) when that
    /// texture is destroyed or disposed, or when this session is; at once if it already was. Derived objects of one
    /// resource go in reverse registration order. Throws when this session did not create <paramref name="resource"/>.
    /// </summary>
    public void DisposeWith(IGpuTexture resource, IDisposable derived)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource is not TrackedTexture t || !ReferenceEquals(t.Session, this))
            throw new ArgumentException($"Texture \"{resource.Label}\" was not created by this GPU Session.", nameof(resource));
        t.Derived.Add(derived);
    }

    /// <summary>
    /// Disposes <paramref name="derived"/> (a bind group or similar built on <paramref name="resource"/>) when that buffer is
    /// destroyed or disposed, or when this session is; at once if it already was. Derived objects of one resource go
    /// in reverse registration order. Throws when this session did not create <paramref name="resource"/>.
    /// </summary>
    public void DisposeWith(IGpuBuffer resource, IDisposable derived)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource is not TrackedBuffer b || !ReferenceEquals(b.Session, this))
            throw new ArgumentException($"Buffer \"{resource.Label}\" was not created by this GPU Session.", nameof(resource));
        b.Derived.Add(derived);
    }

    public void Dispose()
    {
        Action[]? callbacks = null;
        TrackedBuffer[] liveBuffers;
        TrackedTexture[] liveTextures;
        lock (_trackLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_onDispose.Count > 0)
            {
                callbacks = [.. _onDispose];
                _onDispose.Clear();
            }
            liveBuffers = [.. _buffers];
            liveTextures = [.. _textures];
        }
        Device.UncapturedError -= OnUncapturedError;
        var suppressed = Volatile.Read(ref _uncapturedErrorCount) - MaxLoggedUncapturedErrors;
        if (suppressed > 0)
            Console.Error.WriteLine($"[icicle.gpu] {suppressed} additional uncaptured GPU error(s) suppressed.");

        List<Exception>? errors = null;
        try
        {
            if (callbacks is not null)
            {
                for (var i = callbacks.Length - 1; i >= 0; i--)
                {
                    try
                    {
                        callbacks[i]();
                    }
                    catch (Exception ex)
                    {
                        (errors ??= []).Add(ex);
                    }
                }
                lock (_trackLock)
                {
                    liveBuffers = [.. _buffers];
                    liveTextures = [.. _textures];
                }
            }
        }
        finally
        {
            try { Pipelines.Dispose(); } catch (Exception ex) { (errors ??= []).Add(ex); }
            if (_borrowed)
            {
                foreach (var b in liveBuffers)
                {
                    try { b.Destroy(); } catch (Exception ex) { (errors ??= []).Add(ex); }
                    try { b.Dispose(); } catch (Exception ex) { (errors ??= []).Add(ex); }
                }
                foreach (var t in liveTextures)
                {
                    try { t.Destroy(); } catch (Exception ex) { (errors ??= []).Add(ex); }
                    try { t.Dispose(); } catch (Exception ex) { (errors ??= []).Add(ex); }
                }
            }
            else
            {
                foreach (var b in liveBuffers)
                {
                    try { b.Untrack(); } catch (Exception ex) { (errors ??= []).Add(ex); }
                }
                foreach (var t in liveTextures)
                {
                    try { t.Untrack(); } catch (Exception ex) { (errors ??= []).Add(ex); }
                }
                try { Device.Destroy(); } catch (Exception ex) { (errors ??= []).Add(ex); }
                try { Device.Dispose(); } catch (Exception ex) { (errors ??= []).Add(ex); }
                try { _ownedAdapter?.Dispose(); } catch (Exception ex) { (errors ??= []).Add(ex); }
            }
        }

        ThrowCollected(errors);
    }

    internal static void ThrowCollected(List<Exception>? errors)
    {
        if (errors is null) return;
        if (errors.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        throw new AggregateException(errors);
    }

    private async Task<byte[]> ReadBackAsync(
        string label,
        ulong size,
        Action<IGpuCommandEncoder, IGpuBuffer> copy)
    {
        if (size == 0)
            return [];

        var staging = CreateBuffer(new GpuBufferDescriptor
        {
            Label = $"{label} readback",
            Size = size,
            Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.MapRead,
        });
        try
        {
            using var encoder = Device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = staging.Label });
            copy(encoder, staging);
            using var cmd = encoder.Finish();
            Device.Queue.Submit([cmd]);
            await staging.MapAsync(GpuMapMode.Read).ConfigureAwait(false);
            return staging.GetMappedRange(0, size).ToArray();
        }
        catch (GpuAbortException) when (_lostError is not null)
        {
            throw _lostError();
        }
        finally
        {
            staging.Destroy();
            staging.Dispose();
        }
    }

    private void OnUncapturedError(GpuError error)
    {
        var count = Interlocked.Increment(ref _uncapturedErrorCount);
        if (count <= MaxLoggedUncapturedErrors)
            Console.Error.WriteLine($"[icicle.gpu] Uncaptured {error.Type} error: {error.Message}");
        else if (count == MaxLoggedUncapturedErrors + 1)
            Console.Error.WriteLine($"[icicle.gpu] Further uncaptured GPU errors suppressed after {MaxLoggedUncapturedErrors} logs.");
    }

    private void RemoveBuffer(TrackedBuffer buffer)
    {
        lock (_trackLock) _buffers.Remove(buffer);
    }

    private void RemoveTexture(TrackedTexture texture)
    {
        lock (_trackLock) _textures.Remove(texture);
    }

    private static HashSet<string> FeaturesAbove(CapabilityTier tier)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (tier < CapabilityTier.T1) set.Add(IndirectFirstInstanceFeature);
        if (tier < CapabilityTier.T2)
        {
            foreach (var name in MultiDrawFeatures) set.Add(name);
        }
        return set;
    }

    private sealed class SharedSlot<T, TArgs>
    {
        public readonly Lock Gate = new();
        public T? Value;
        public TArgs? Args;
    }

    private sealed class DerivedObjects
    {
        private readonly Lock _gate = new();
        private List<IDisposable>? _items;
        private bool _released;

        public void Add(IDisposable derived)
        {
            ArgumentNullException.ThrowIfNull(derived);
            lock (_gate)
            {
                if (!_released)
                {
                    (_items ??= []).Add(derived);
                    return;
                }
            }
            derived.Dispose();
        }

        public void Release()
        {
            List<IDisposable>? items;
            lock (_gate)
            {
                if (_released) return;
                _released = true;
                items = _items;
                _items = null;
            }
            if (items is null) return;
            List<Exception>? errors = null;
            for (var i = items.Count - 1; i >= 0; i--)
            {
                try { items[i].Dispose(); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            ThrowCollected(errors);
        }
    }

    private sealed class TrackedBuffer(IGpuBuffer inner, GpuSession session) : IGpuBuffer, IGpuUnwrappable
    {
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }
        public ulong Size => inner.Size;
        public GpuBufferUsage Usage => inner.Usage;
        public GpuBufferMapState MapState => inner.MapState;

        public Task MapAsync(GpuMapMode mode, ulong offset = 0, ulong? size = null) =>
            inner.MapAsync(mode, offset, size);
        public Span<byte> GetMappedRange(ulong offset = 0, ulong? size = null) =>
            inner.GetMappedRange(offset, size);
        public Memory<byte> GetMappedMemory(ulong offset = 0, ulong? size = null) =>
            inner.GetMappedMemory(offset, size);
        public void Unmap() => inner.Unmap();

        public GpuSession Session => session;
        public DerivedObjects Derived { get; } = new();

        public void Untrack()
        {
            session.RemoveBuffer(this);
            Derived.Release();
        }

        public void Destroy()
        {
            try { Untrack(); }
            finally { inner.Destroy(); }
        }

        public void Dispose()
        {
            try { Untrack(); }
            finally { inner.Dispose(); }
        }
    }

    private sealed class TrackedTexture(IGpuTexture inner, GpuSession session) : INativeGpuTexture, IGpuUnwrappable
    {
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }
        public uint Width => inner.Width;
        public uint Height => inner.Height;
        public uint DepthOrArrayLayers => inner.DepthOrArrayLayers;
        public uint MipLevelCount => inner.MipLevelCount;
        public uint SampleCount => inner.SampleCount;
        public GpuTextureDimension Dimension => inner.Dimension;
        public GpuTextureFormat Format => inner.Format;
        public GpuTextureUsage Usage => inner.Usage;

        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) =>
            inner.CreateView(descriptor);

        public ulong GetVulkanImage() =>
            inner is INativeGpuTexture native ? native.GetVulkanImage() : 0;

        public GpuSession Session => session;
        public DerivedObjects Derived { get; } = new();

        public void Untrack()
        {
            session.RemoveTexture(this);
            Derived.Release();
        }

        public void Destroy()
        {
            try { Untrack(); }
            finally { inner.Destroy(); }
        }

        public void Dispose()
        {
            try { Untrack(); }
            finally { inner.Dispose(); }
        }
    }
}
