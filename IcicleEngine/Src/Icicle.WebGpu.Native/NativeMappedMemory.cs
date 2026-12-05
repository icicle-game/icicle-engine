using System.Buffers;

namespace Icicle.WebGpu.Native;

/// <summary>Zero-copy MemoryManager over a mapped wgpu-native buffer pointer; invalidated on unmap or destroy.</summary>
internal sealed unsafe class NativeMappedMemory(void* pointer, int length) : MemoryManager<byte>
{
    private nint _pointer = (nint)pointer;
    private int _length = length;

    internal void Invalidate()
    {
        // Clear pointer before length so readers reading length then pointer never see a torn (non-null, 0) pair.
        Interlocked.Exchange(ref _pointer, 0);
        Volatile.Write(ref _length, 0);
    }

    public override Span<byte> GetSpan()
    {
        var len = Volatile.Read(ref _length);
        var ptr = Volatile.Read(ref _pointer);
        if (ptr == 0)
            throw new ObjectDisposedException(nameof(NativeMappedMemory), "Mapped buffer range is no longer valid.");
        return new Span<byte>((void*)ptr, len);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        var len = Volatile.Read(ref _length);
        var ptr = Volatile.Read(ref _pointer);
        if (ptr == 0)
            throw new ObjectDisposedException(nameof(NativeMappedMemory), "Mapped buffer range is no longer valid.");
        if ((uint)elementIndex > (uint)len)
            throw new ArgumentOutOfRangeException(nameof(elementIndex));
        return new MemoryHandle((byte*)ptr + elementIndex);
    }

    public override void Unpin() { }

    protected override void Dispose(bool disposing) => Invalidate();
}
