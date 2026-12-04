using System.Buffers;

namespace Icicle.WebGpu.Native;

/// <summary>Zero-copy MemoryManager over a mapped wgpu-native buffer pointer; invalidated on unmap or destroy.</summary>
internal sealed unsafe class NativeMappedMemory(void* pointer, int length) : MemoryManager<byte>
{
    private void* _pointer = pointer;
    private int _length = length;

    internal void Invalidate()
    {
        _pointer = null;
        _length = 0;
    }

    public override Span<byte> GetSpan()
    {
        var ptr = _pointer;
        if (ptr is null)
            throw new ObjectDisposedException(nameof(NativeMappedMemory), "Mapped buffer range is no longer valid.");
        return new Span<byte>(ptr, _length);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        var ptr = _pointer;
        if (ptr is null)
            throw new ObjectDisposedException(nameof(NativeMappedMemory), "Mapped buffer range is no longer valid.");
        if ((uint)elementIndex > (uint)_length)
            throw new ArgumentOutOfRangeException(nameof(elementIndex));
        return new MemoryHandle((byte*)ptr + elementIndex);
    }

    public override void Unpin() { }

    protected override void Dispose(bool disposing) => Invalidate();
}
