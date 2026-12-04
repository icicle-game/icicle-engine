using System.Buffers.Binary;
using Icicle.Gpu;

namespace Icicle.WebGpu.Native;

/// <summary>Zero-allocation hot-path binary encoders matching icicle_webgpu C ABI layouts.</summary>
public static class NativeBinaryPackers
{
    public const ulong WholeSize = ulong.MaxValue;
    public const uint QuerySetIndexUndefined = 0xFFFFFFFFu;
    public const int BindGroupWordsPerEntry = 4;
    public const int RenderPassHeaderBytes = 64;
    public const int RenderPassColorBytes = 64;

    public readonly record struct PackedBindGroupItem(
        uint Binding,
        uint Kind,
        ulong Handle,
        ulong Offset = 0,
        ulong Size = 0);

    public readonly record struct PackedColorAttachment(
        ulong ViewHandle,
        ulong ResolveTargetHandle,
        uint? DepthSlice,
        GpuLoadOp LoadOp,
        GpuStoreOp StoreOp,
        GpuColor? ClearValue);

    public readonly record struct PackedDepthAttachment(
        ulong ViewHandle,
        float? DepthClearValue,
        uint StencilClearValue,
        GpuLoadOp? DepthLoadOp,
        GpuStoreOp? DepthStoreOp,
        GpuLoadOp? StencilLoadOp,
        GpuStoreOp? StencilStoreOp,
        bool DepthReadOnly,
        bool StencilReadOnly);

    public readonly record struct PackedTimestampWrites(
        ulong QuerySetHandle,
        uint? BeginIndex,
        uint? EndIndex);

    /// <summary>Packs bind group entries into 4 u64 words (32 bytes) per entry.</summary>
    public static void PackBindGroupItems(ReadOnlySpan<PackedBindGroupItem> items, Span<ulong> dest)
    {
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var b = i * BindGroupWordsPerEntry;
            dest[b + 0] = ((ulong)item.Kind << 32) | item.Binding;
            dest[b + 1] = item.Handle;
            dest[b + 2] = item.Offset;
            dest[b + 3] = item.Size;
        }
    }

    public static int RenderPassByteLength(int colorCount) =>
        RenderPassHeaderBytes + colorCount * RenderPassColorBytes;

    /// <summary>Packs a render pass descriptor into a 64-byte header followed by N * 64-byte color attachments.</summary>
    public static void PackRenderPass(
        Span<byte> dest,
        ReadOnlySpan<PackedColorAttachment> colors,
        in PackedDepthAttachment? depth,
        in PackedTimestampWrites? timestampWrites,
        ulong occlusionQuerySetHandle)
    {
        var needed = RenderPassByteLength(colors.Length);
        dest.Slice(0, needed).Clear();

        uint flags = 0;
        if (depth.HasValue) flags |= 1u;
        if (timestampWrites.HasValue) flags |= 2u;

        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(0, 4), (uint)colors.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(4, 4), flags);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(8, 8), occlusionQuerySetHandle);

        if (timestampWrites is { } ts)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(16, 8), ts.QuerySetHandle);
            BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(24, 4), ts.BeginIndex ?? QuerySetIndexUndefined);
            BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(28, 4), ts.EndIndex ?? QuerySetIndexUndefined);
        }

        if (depth is { } d)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(32, 8), d.ViewHandle);
            BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(40, 4), d.DepthClearValue ?? float.NaN);
            BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(44, 4), d.StencilClearValue);
            var ops =
                EncodeLoadOp(d.DepthLoadOp) |
                (EncodeStoreOp(d.DepthStoreOp) << 8) |
                (EncodeLoadOp(d.StencilLoadOp) << 16) |
                (EncodeStoreOp(d.StencilStoreOp) << 24);
            BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(48, 4), ops);
            uint ro = (d.DepthReadOnly ? 1u : 0u) | (d.StencilReadOnly ? 2u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(52, 4), ro);
        }

        for (var i = 0; i < colors.Length; i++)
        {
            var att = colors[i];
            var slice = dest.Slice(RenderPassHeaderBytes + i * RenderPassColorBytes, RenderPassColorBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(0, 8), att.ViewHandle);
            if (att.ViewHandle == 0) continue;
            BinaryPrimitives.WriteUInt64LittleEndian(slice.Slice(8, 8), att.ResolveTargetHandle);
            BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(16, 4), att.DepthSlice ?? QuerySetIndexUndefined);
            var packedOps =
                EncodeLoadOp(att.LoadOp) |
                (EncodeStoreOp(att.StoreOp) << 8) |
                (att.ClearValue.HasValue ? 1u << 16 : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(slice.Slice(20, 4), packedOps);
            if (att.ClearValue is { } cv)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(slice.Slice(24, 8), cv.R);
                BinaryPrimitives.WriteDoubleLittleEndian(slice.Slice(32, 8), cv.G);
                BinaryPrimitives.WriteDoubleLittleEndian(slice.Slice(40, 8), cv.B);
                BinaryPrimitives.WriteDoubleLittleEndian(slice.Slice(48, 8), cv.A);
            }
        }
    }

    internal static uint EncodeLoadOp(GpuLoadOp? op) => op switch
    {
        GpuLoadOp.Clear => 1u,
        GpuLoadOp.Load => 2u,
        _ => 0u,
    };

    internal static uint EncodeStoreOp(GpuStoreOp? op) => op switch
    {
        GpuStoreOp.Store => 1u,
        GpuStoreOp.Discard => 2u,
        _ => 0u,
    };

    internal static uint EncodeAspectCode(GpuTextureAspect aspect) => aspect switch
    {
        GpuTextureAspect.StencilOnly => 1u,
        GpuTextureAspect.DepthOnly => 2u,
        _ => 0u,
    };
}
