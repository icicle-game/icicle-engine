using System.Runtime.InteropServices;
using Icicle.Gpu;

namespace Icicle.Render;

/// <summary>Helpers for uploading word arrays into growable WebGPU storage buffers.</summary>
public static class StorageWords
{
    /// <summary>Writes <paramref name="words"/> to a storage buffer, replacing <paramref name="buffer"/> with a bigger one when it no longer fits.</summary>
    public static IGpuBuffer Upload(
        GpuSession session,
        string label,
        IGpuBuffer? buffer,
        ReadOnlySpan<uint> words) =>
        UploadBytes(session, label, buffer, MemoryMarshal.AsBytes(words));

    /// <summary>Writes <paramref name="words"/> to a storage buffer, replacing <paramref name="buffer"/> with a bigger one when it no longer fits.</summary>
    public static IGpuBuffer Upload(
        GpuSession session,
        string label,
        IGpuBuffer? buffer,
        ReadOnlySpan<float> words) =>
        UploadBytes(session, label, buffer, MemoryMarshal.AsBytes(words));

    private static IGpuBuffer UploadBytes(
        GpuSession session,
        string label,
        IGpuBuffer? buffer,
        ReadOnlySpan<byte> bytes)
    {
        var byteLen = (ulong)bytes.Length;
        var target = buffer;
        if (target is null || target.Size < byteLen)
        {
            if (target is not null)
            {
                target.Destroy();
                target.Dispose();
            }
            var most = session.Device.Limits.MaxStorageBufferBindingSize;
            var doubled = byteLen > most / 2 ? most : byteLen * 2;
            var size = Math.Max(16UL, Math.Max(byteLen, doubled));
            target = session.CreateBuffer(new GpuBufferDescriptor
            {
                Label = label,
                Size = size,
                Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
            });
        }
        if (bytes.Length > 0)
            session.Device.Queue.WriteBuffer(target, 0, bytes);
        return target;
    }
}
