namespace Icicle.Gpu;

// The adapter holds its buffer lock across each transition and the associated platform call.
internal struct BufferMapping(ulong capacity, bool mappedAtCreation)
{
    private long _generation;
    public bool Destroyed { get; private set; }
    public GpuBufferMapState State { get; private set; } = mappedAtCreation ? GpuBufferMapState.Mapped : GpuBufferMapState.Unmapped;
    public GpuMapMode Mode { get; private set; } = mappedAtCreation ? GpuMapMode.Write : GpuMapMode.None;
    public ulong Offset { get; private set; }
    public ulong Size { get; private set; } = mappedAtCreation ? capacity : 0;

    public long Begin(GpuMapMode mode, ulong offset, ulong? size)
    {
        if (mode is not (GpuMapMode.Read or GpuMapMode.Write))
            throw new GpuException($"Invalid GpuMapMode ({mode}): must be Read or Write.");
        if (Destroyed)
            throw new GpuAbortException("Buffer was destroyed.");
        if (State != GpuBufferMapState.Unmapped)
            throw new GpuException("Buffer is already mapped or pending.");
        if (offset > capacity || size > capacity - offset)
            throw new GpuException($"MapAsync range ({offset}..+{size}) exceeds buffer size ({capacity}).");
        Mode = mode;
        Offset = offset;
        Size = size ?? capacity - offset;
        State = GpuBufferMapState.Pending;
        return ++_generation;
    }

    public void Complete(long generation)
    {
        if (generation != _generation || State != GpuBufferMapState.Pending)
            throw new GpuAbortException("Buffer was unmapped or destroyed before MapAsync resolved.");
        State = GpuBufferMapState.Mapped;
    }

    public void Cancel(long generation)
    {
        if (generation == _generation && State == GpuBufferMapState.Pending) Reset();
    }

    public void Reset(bool destroy = false)
    {
        Destroyed |= destroy;
        State = GpuBufferMapState.Unmapped;
        Mode = GpuMapMode.None;
        Offset = Size = 0;
    }

    public ulong RangeSize(ulong offset, ulong? size)
    {
        if (State != GpuBufferMapState.Mapped)
            throw new GpuException("Buffer is not mapped.");
        if (offset < Offset || offset - Offset > Size || size > Size - (offset - Offset))
            throw new GpuException($"Mapped range ({offset}..+{size}) is outside mapped region ({Offset}..+{Size}).");
        return size ?? Size - (offset - Offset);
    }
}
