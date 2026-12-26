namespace Icicle.Gpu;

/// <summary>
/// Base of the objects both WebGPU adapters hand out, and the one rule for using them after <see cref="Dispose"/>: the
/// call throws <see cref="ObjectDisposedException"/>. A device whose <see cref="IGpuDevice.Lost"/> is complete is the
/// exception, because its objects go away under their users: no call on it or them reaches the GPU, and what it still
/// creates is inert. <see cref="Dispose"/> and <c>Destroy</c> may always be called again.
/// </summary>
public abstract class GpuObject : IDisposable
{
    private nint _handle;
    private string _label;
    private bool _disposed;
    private bool _shared;

    /// <param name="handle">What the adapter calls the object by; 0 when the device could not make it.</param>
    protected GpuObject(IGpuDevice device, nint handle, string label)
    {
        Device = device;
        _handle = handle;
        _label = label;
    }

    protected IGpuDevice Device { get; }

    public string Label
    {
        get => _label;
        set
        {
            _label = value ?? string.Empty;
            if (Handle is var handle and not 0) Relabel(handle, _label);
        }
    }

    protected virtual void Relabel(nint handle, string label) { }

    /// <summary>The handle as long as this holds one, for <c>Destroy</c>; every other call asks <see cref="Use()"/>.</summary>
    protected nint Handle => Volatile.Read(ref _handle);

    /// <summary>The handle for one call; 0 when the call does nothing.</summary>
    protected internal nint Use()
    {
        if (Device.Lost.IsCompleted) return 0;
        var handle = Handle;
        if (handle == 0 && Volatile.Read(ref _disposed))
            throw new ObjectDisposedException(GetType().Name, $"\"{Label}\" was used after it was disposed.");
        return handle;
    }

    protected bool Use(out nint self) => (self = Use()) != 0;

    protected bool Use(object other, out nint self, out nint handle)
    {
        self = Use();
        handle = HandleOf(other);
        return self != 0 && handle != 0;
    }

    protected bool Use(object first, object second, out nint self, out nint firstHandle, out nint secondHandle)
    {
        secondHandle = HandleOf(second);
        return Use(first, out self, out firstHandle) && secondHandle != 0;
    }

    /// <summary>The handle of an object a call was given; 0 when the call does nothing.</summary>
    protected internal static nint HandleOf(object other) => GpuUnwrap.Unwrap<GpuObject>(other).Use();

    /// <summary>
    /// Keeps the first child made for <paramref name="slot"/>. It belongs to this object: disposing it does nothing, and
    /// it goes with its parent.
    /// </summary>
    private protected static GpuObject Share(ref GpuObject? slot, GpuObject made)
    {
        made._shared = true;
        if (Interlocked.CompareExchange(ref slot, made, null) is not { } first) return made;
        made.Free();
        return first;
    }

    private protected static void FreeShared(ref GpuObject? slot) => Interlocked.Exchange(ref slot, null)?.Free();

    public virtual void Dispose()
    {
        if (!_shared) Free();
    }

    protected internal virtual void Free()
    {
        Volatile.Write(ref _disposed, true);
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0) Release(handle);
        GC.SuppressFinalize(this);
    }

    protected abstract void Release(nint handle);
}

/// <summary>The handles one call is given. The call does nothing once any of them is 0.</summary>
internal struct GpuHandles(nint self)
{
    public bool Live { get; private set; } = self != 0;

    public nint Of(object used)
    {
        var handle = GpuObject.HandleOf(used);
        Live &= handle != 0;
        return handle;
    }

    public nint OfOptional(object? used) => used is null ? 0 : Of(used);
}

/// <summary>A texture and its default view, which every caller that asks for no particular view shares.</summary>
public abstract class GpuTextureBase : GpuObject, IGpuTexture
{
    private GpuObject? _defaultView;
    private bool _destroyed;

    protected GpuTextureBase(IGpuDevice device, nint handle, GpuTextureDescriptor descriptor)
        : base(device, handle, descriptor.Label)
    {
        Width = descriptor.Size.Width;
        Height = descriptor.Size.Height;
        DepthOrArrayLayers = descriptor.Size.DepthOrArrayLayers;
        MipLevelCount = descriptor.MipLevelCount;
        SampleCount = descriptor.SampleCount;
        Dimension = descriptor.Dimension;
        Format = descriptor.Format;
        Usage = descriptor.Usage;
    }

    public uint Width { get; }
    public uint Height { get; }
    public uint DepthOrArrayLayers { get; }
    public uint MipLevelCount { get; }
    public uint SampleCount { get; }
    public GpuTextureDimension Dimension { get; }
    public GpuTextureFormat Format { get; }
    public GpuTextureUsage Usage { get; }
    protected bool Destroyed => Volatile.Read(ref _destroyed);

    public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null)
    {
        var handle = Use();
        var plain = descriptor is null || descriptor == PlainView;
        if (!plain || handle == 0 || Destroyed) return (IGpuTextureView)MakeView(handle, descriptor);
        var view = Volatile.Read(ref _defaultView) ?? Share(ref _defaultView, MakeView(handle, null));
        if (Destroyed) FreeShared(ref _defaultView);
        return (IGpuTextureView)view;
    }

    private static readonly GpuTextureViewDescriptor PlainView = new();

    /// <summary>Makes an <see cref="IGpuTextureView"/>; an inert one for a <paramref name="handle"/> of 0.</summary>
    protected abstract GpuObject MakeView(nint handle, GpuTextureViewDescriptor? descriptor);

    public void Destroy()
    {
        Volatile.Write(ref _destroyed, true);
        FreeShared(ref _defaultView);
        if (Handle is var handle and not 0) DestroyHandle(handle);
    }

    protected abstract void DestroyHandle(nint handle);

    protected internal override void Free()
    {
        Volatile.Write(ref _destroyed, true);
        FreeShared(ref _defaultView);
        base.Free();
    }
}

/// <summary>A pipeline and its bind group layouts, which every caller of <see cref="GetBindGroupLayout"/> shares.</summary>
public abstract class GpuPipelineBase(IGpuDevice device, nint handle, string label) : GpuObject(device, handle, label)
{
    private readonly GpuObject?[] _layouts = new GpuObject?[8];

    public IGpuBindGroupLayout GetBindGroupLayout(uint index)
    {
        var handle = Use();
        if (handle == 0 || index >= _layouts.Length) return (IGpuBindGroupLayout)MakeLayout(handle, index);
        ref var slot = ref _layouts[index];
        return (IGpuBindGroupLayout)(Volatile.Read(ref slot) ?? Share(ref slot, MakeLayout(handle, index)));
    }

    /// <summary>Makes an <see cref="IGpuBindGroupLayout"/>; an inert one for a <paramref name="handle"/> of 0.</summary>
    protected abstract GpuObject MakeLayout(nint handle, uint index);

    protected internal override void Free()
    {
        foreach (ref var layout in _layouts.AsSpan()) FreeShared(ref layout);
        base.Free();
    }
}
