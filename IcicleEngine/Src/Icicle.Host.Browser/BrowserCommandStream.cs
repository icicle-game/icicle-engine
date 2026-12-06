using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Icicle.Gpu;

namespace Icicle.Host.Browser;

public enum BrowserGpuOpcode : byte
{
    BeginRenderPass = 1,
    BeginComputePass = 2,
    SetPipeline = 3,
    SetBindGroup = 4,
    SetVertexBuffer = 5,
    SetIndexBuffer = 6,
    SetViewport = 7,
    SetScissorRect = 8,
    SetBlendConstant = 9,
    SetStencilReference = 10,
    Draw = 11,
    DrawIndexed = 12,
    DrawIndirect = 13,
    DrawIndexedIndirect = 14,
    MultiDrawIndirect = 15,
    MultiDrawIndexedIndirect = 16,
    ExecuteBundles = 17,
    BeginOcclusionQuery = 18,
    EndOcclusionQuery = 19,
    DispatchWorkgroups = 20,
    DispatchWorkgroupsIndirect = 21,
    EndPass = 22,
    CopyBufferToBuffer = 23,
    CopyBufferToTexture = 24,
    CopyTextureToBuffer = 25,
    CopyTextureToTexture = 26,
    ClearBuffer = 27,
    ResolveQuerySet = 28,
    PushDebugGroup = 29,
    PopDebugGroup = 30,
    InsertDebugMarker = 31,
    SetLabel = 32,
}

public readonly record struct BrowserGpuCommand(
    BrowserGpuOpcode Opcode,
    int Target,
    int HandleA = 0,
    int HandleB = 0,
    uint U0 = 0,
    uint U1 = 0,
    uint U2 = 0,
    uint U3 = 0,
    float F0 = 0,
    float F1 = 0,
    float F2 = 0,
    float F3 = 0,
    float F4 = 0,
    float F5 = 0,
    double D0 = 0,
    double D1 = 0,
    double D2 = 0,
    double D3 = 0,
    string? Text = null,
    uint[]? UIntArgs = null,
    int[]? IntArgs = null);

/// <summary>
/// Reusable little-endian binary command buffer batching WebGPU encoder and pass commands
/// for single-call replay in <c>icicle-browser.js</c> via <c>gpuReplayCommands</c>.
/// </summary>
public sealed class BrowserCommandStream
{
    private const int DefaultCapacity = 4096;
    private byte[] _buffer;
    private int _length;
    private int _nextLocalPass = -1;

    public BrowserCommandStream(int initialCapacity = DefaultCapacity)
    {
        _buffer = new byte[Math.Max(16, initialCapacity)];
    }

    public int Length => _length;
    public bool IsEmpty => _length == 0;
    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);

    public void Reset()
    {
        _length = 0;
        _nextLocalPass = -1;
    }

    // Pass descriptors are fixed-layout binary (handles + op codes) so neither side builds or parses JSON per pass.
    public int WriteBeginRenderPass(
        int encoderHandle,
        GpuRenderPassDescriptor descriptor,
        Func<IGpuTextureView, int> viewHandle,
        Func<IGpuQuerySet, int> queryHandle)
    {
        var slot = _nextLocalPass--;
        WriteOp(BrowserGpuOpcode.BeginRenderPass);
        WriteI32(slot);
        WriteI32(encoderHandle);
        WriteUtf8(descriptor.Label);
        var colors = descriptor.ColorAttachments;
        WriteI32(colors.Count);
        for (var i = 0; i < colors.Count; i++)
        {
            var a = colors[i];
            WriteI32(a.View is null ? 0 : viewHandle(a.View));
            WriteI32(a.ResolveTarget is null ? 0 : viewHandle(a.ResolveTarget));
            WriteF64(a.DepthSlice ?? -1.0);
            WriteU8(LoadOpCode(a.LoadOp));
            WriteU8(StoreOpCode(a.StoreOp));
            var clear = a.ClearValue.GetValueOrDefault();
            WriteU8(a.ClearValue.HasValue ? (byte)1 : (byte)0);
            WriteF64(clear.R);
            WriteF64(clear.G);
            WriteF64(clear.B);
            WriteF64(clear.A);
        }

        var ds = descriptor.DepthStencilAttachment.GetValueOrDefault();
        WriteU8((byte)((descriptor.DepthStencilAttachment.HasValue ? 1 : 0)
            | (ds.DepthClearValue.HasValue ? 2 : 0)
            | (ds.DepthReadOnly ? 4 : 0)
            | (ds.StencilReadOnly ? 8 : 0)));
        WriteI32(descriptor.DepthStencilAttachment.HasValue ? viewHandle(ds.View) : 0);
        WriteF32(ds.DepthClearValue.GetValueOrDefault());
        WriteU8(LoadOpCode(ds.DepthLoadOp));
        WriteU8(StoreOpCode(ds.DepthStoreOp));
        WriteU32(ds.StencilClearValue);
        WriteU8(LoadOpCode(ds.StencilLoadOp));
        WriteU8(StoreOpCode(ds.StencilStoreOp));

        WriteI32(descriptor.OcclusionQuerySet is null ? 0 : queryHandle(descriptor.OcclusionQuerySet));
        WriteTimestampWrites(descriptor.TimestampWrites, queryHandle);
        return slot;
    }

    public int WriteBeginComputePass(int encoderHandle, GpuComputePassDescriptor? descriptor, Func<IGpuQuerySet, int> queryHandle)
    {
        var slot = _nextLocalPass--;
        WriteOp(BrowserGpuOpcode.BeginComputePass);
        WriteI32(slot);
        WriteI32(encoderHandle);
        WriteUtf8(descriptor?.Label ?? string.Empty);
        WriteTimestampWrites(descriptor?.TimestampWrites, queryHandle);
        return slot;
    }

    public void WriteSetPipeline(int passHandle, int pipelineHandle)
    {
        Ensure(9);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.SetPipeline;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteInt32LittleEndian(s[5..], pipelineHandle);
        _length += 9;
    }

    public void WriteSetBindGroup(int passHandle, uint index, int bindGroupHandle, ReadOnlySpan<uint> dynamicOffsets)
    {
        var total = 17 + dynamicOffsets.Length * 4;
        Ensure(total);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.SetBindGroup;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], index);
        BinaryPrimitives.WriteInt32LittleEndian(s[9..], bindGroupHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[13..], (uint)dynamicOffsets.Length);
        var off = 17;
        for (var i = 0; i < dynamicOffsets.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[off..], dynamicOffsets[i]);
            off += 4;
        }
        _length += total;
    }

    public void WriteSetVertexBuffer(int passHandle, uint slot, int bufferHandle, double offset, double size)
    {
        Ensure(29);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.SetVertexBuffer;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], slot);
        BinaryPrimitives.WriteInt32LittleEndian(s[9..], bufferHandle);
        BinaryPrimitives.WriteDoubleLittleEndian(s[13..], offset);
        BinaryPrimitives.WriteDoubleLittleEndian(s[21..], size);
        _length += 29;
    }

    public void WriteSetIndexBuffer(int passHandle, int bufferHandle, GpuIndexFormat format, double offset, double size)
    {
        Ensure(26);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.SetIndexBuffer;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteInt32LittleEndian(s[5..], bufferHandle);
        s[9] = format == GpuIndexFormat.Uint32 ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteDoubleLittleEndian(s[10..], offset);
        BinaryPrimitives.WriteDoubleLittleEndian(s[18..], size);
        _length += 26;
    }

    public void WriteSetViewport(int passHandle, float x, float y, float width, float height, float minDepth, float maxDepth)
    {
        Ensure(29);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.SetViewport;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteSingleLittleEndian(s[5..], x);
        BinaryPrimitives.WriteSingleLittleEndian(s[9..], y);
        BinaryPrimitives.WriteSingleLittleEndian(s[13..], width);
        BinaryPrimitives.WriteSingleLittleEndian(s[17..], height);
        BinaryPrimitives.WriteSingleLittleEndian(s[21..], minDepth);
        BinaryPrimitives.WriteSingleLittleEndian(s[25..], maxDepth);
        _length += 29;
    }

    public void WriteSetScissorRect(int passHandle, uint x, uint y, uint width, uint height)
    {
        Ensure(21);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.SetScissorRect;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], x);
        BinaryPrimitives.WriteUInt32LittleEndian(s[9..], y);
        BinaryPrimitives.WriteUInt32LittleEndian(s[13..], width);
        BinaryPrimitives.WriteUInt32LittleEndian(s[17..], height);
        _length += 21;
    }

    public void WriteSetBlendConstant(int passHandle, double r, double g, double b, double a)
    {
        Ensure(37);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.SetBlendConstant;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteDoubleLittleEndian(s[5..], r);
        BinaryPrimitives.WriteDoubleLittleEndian(s[13..], g);
        BinaryPrimitives.WriteDoubleLittleEndian(s[21..], b);
        BinaryPrimitives.WriteDoubleLittleEndian(s[29..], a);
        _length += 37;
    }

    public void WriteSetStencilReference(int passHandle, uint reference)
    {
        Ensure(9);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.SetStencilReference;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], reference);
        _length += 9;
    }

    public void WriteDraw(int passHandle, uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance)
    {
        Ensure(21);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.Draw;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], vertexCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s[9..], instanceCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s[13..], firstVertex);
        BinaryPrimitives.WriteUInt32LittleEndian(s[17..], firstInstance);
        _length += 21;
    }

    public void WriteDrawIndexed(int passHandle, uint indexCount, uint instanceCount, uint firstIndex, int baseVertex, uint firstInstance)
    {
        Ensure(25);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.DrawIndexed;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], indexCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s[9..], instanceCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s[13..], firstIndex);
        BinaryPrimitives.WriteInt32LittleEndian(s[17..], baseVertex);
        BinaryPrimitives.WriteUInt32LittleEndian(s[21..], firstInstance);
        _length += 25;
    }

    public void WriteDrawIndirect(int passHandle, int bufferHandle, double offset) =>
        WriteBufferOffsetOp(BrowserGpuOpcode.DrawIndirect, passHandle, bufferHandle, offset);

    public void WriteDrawIndexedIndirect(int passHandle, int bufferHandle, double offset) =>
        WriteBufferOffsetOp(BrowserGpuOpcode.DrawIndexedIndirect, passHandle, bufferHandle, offset);

    public void WriteMultiDrawIndirect(int passHandle, int bufferHandle, double offset, uint maxCount, int countBufferHandle, double countOffset) =>
        WriteMultiDrawOp(BrowserGpuOpcode.MultiDrawIndirect, passHandle, bufferHandle, offset, maxCount, countBufferHandle, countOffset);

    public void WriteMultiDrawIndexedIndirect(int passHandle, int bufferHandle, double offset, uint maxCount, int countBufferHandle, double countOffset) =>
        WriteMultiDrawOp(BrowserGpuOpcode.MultiDrawIndexedIndirect, passHandle, bufferHandle, offset, maxCount, countBufferHandle, countOffset);

    public void WriteExecuteBundles(int passHandle, ReadOnlySpan<int> bundleHandles)
    {
        var total = 9 + bundleHandles.Length * 4;
        Ensure(total);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.ExecuteBundles;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], (uint)bundleHandles.Length);
        var off = 9;
        for (var i = 0; i < bundleHandles.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(s[off..], bundleHandles[i]);
            off += 4;
        }
        _length += total;
    }

    public void WriteBeginOcclusionQuery(int passHandle, uint queryIndex)
    {
        Ensure(9);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.BeginOcclusionQuery;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], queryIndex);
        _length += 9;
    }

    public void WriteEndOcclusionQuery(int passHandle) =>
        WriteHandleOnlyOp(BrowserGpuOpcode.EndOcclusionQuery, passHandle);

    public void WriteDispatchWorkgroups(int passHandle, uint x, uint y, uint z)
    {
        Ensure(17);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.DispatchWorkgroups;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], x);
        BinaryPrimitives.WriteUInt32LittleEndian(s[9..], y);
        BinaryPrimitives.WriteUInt32LittleEndian(s[13..], z);
        _length += 17;
    }

    public void WriteDispatchWorkgroupsIndirect(int passHandle, int bufferHandle, double offset) =>
        WriteBufferOffsetOp(BrowserGpuOpcode.DispatchWorkgroupsIndirect, passHandle, bufferHandle, offset);

    public void WriteEndPass(int passHandle) =>
        WriteHandleOnlyOp(BrowserGpuOpcode.EndPass, passHandle);

    public void WriteCopyBufferToBuffer(int encoderHandle, int src, double srcOffset, int dst, double dstOffset, double size)
    {
        Ensure(37);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.CopyBufferToBuffer;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], encoderHandle);
        BinaryPrimitives.WriteInt32LittleEndian(s[5..], src);
        BinaryPrimitives.WriteDoubleLittleEndian(s[9..], srcOffset);
        BinaryPrimitives.WriteInt32LittleEndian(s[17..], dst);
        BinaryPrimitives.WriteDoubleLittleEndian(s[21..], dstOffset);
        BinaryPrimitives.WriteDoubleLittleEndian(s[29..], size);
        _length += 37;
    }

    public void WriteCopyBufferToTexture(int encoderHandle, string descriptorJson) =>
        WriteHandleStringOp(BrowserGpuOpcode.CopyBufferToTexture, encoderHandle, descriptorJson);

    public void WriteCopyTextureToBuffer(int encoderHandle, string descriptorJson) =>
        WriteHandleStringOp(BrowserGpuOpcode.CopyTextureToBuffer, encoderHandle, descriptorJson);

    public void WriteCopyTextureToTexture(int encoderHandle, string descriptorJson) =>
        WriteHandleStringOp(BrowserGpuOpcode.CopyTextureToTexture, encoderHandle, descriptorJson);

    public void WriteClearBuffer(int encoderHandle, int bufferHandle, double offset, double size)
    {
        Ensure(25);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.ClearBuffer;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], encoderHandle);
        BinaryPrimitives.WriteInt32LittleEndian(s[5..], bufferHandle);
        BinaryPrimitives.WriteDoubleLittleEndian(s[9..], offset);
        BinaryPrimitives.WriteDoubleLittleEndian(s[17..], size);
        _length += 25;
    }

    public void WriteResolveQuerySet(int encoderHandle, int querySetHandle, uint firstQuery, uint queryCount, int destination, double destinationOffset)
    {
        Ensure(29);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)BrowserGpuOpcode.ResolveQuerySet;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], encoderHandle);
        BinaryPrimitives.WriteInt32LittleEndian(s[5..], querySetHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(s[9..], firstQuery);
        BinaryPrimitives.WriteUInt32LittleEndian(s[13..], queryCount);
        BinaryPrimitives.WriteInt32LittleEndian(s[17..], destination);
        BinaryPrimitives.WriteDoubleLittleEndian(s[21..], destinationOffset);
        _length += 29;
    }

    public void WritePushDebugGroup(int encoderHandle, string label) =>
        WriteHandleStringOp(BrowserGpuOpcode.PushDebugGroup, encoderHandle, label);

    public void WritePopDebugGroup(int encoderHandle) =>
        WriteHandleOnlyOp(BrowserGpuOpcode.PopDebugGroup, encoderHandle);

    public void WriteInsertDebugMarker(int encoderHandle, string label) =>
        WriteHandleStringOp(BrowserGpuOpcode.InsertDebugMarker, encoderHandle, label);

    public void WriteSetLabel(int handle, string label) =>
        WriteHandleStringOp(BrowserGpuOpcode.SetLabel, handle, label);

    public static IReadOnlyList<BrowserGpuCommand> Decode(ReadOnlySpan<byte> bytes)
    {
        var list = new List<BrowserGpuCommand>();
        var pos = 0;
        while (pos < bytes.Length)
        {
            var op = (BrowserGpuOpcode)bytes[pos++];
            switch (op)
            {
                case BrowserGpuOpcode.BeginRenderPass:
                case BrowserGpuOpcode.BeginComputePass:
                {
                    var slot = ReadI32(bytes, ref pos);
                    var enc = ReadI32(bytes, ref pos);
                    var json = op == BrowserGpuOpcode.BeginRenderPass
                        ? ReadRenderPassJson(bytes, ref pos)
                        : ReadComputePassJson(bytes, ref pos);
                    list.Add(new BrowserGpuCommand(op, slot, HandleA: enc, Text: json));
                    break;
                }
                case BrowserGpuOpcode.SetPipeline:
                    list.Add(new BrowserGpuCommand(op, ReadI32(bytes, ref pos), HandleA: ReadI32(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.SetBindGroup:
                {
                    var pass = ReadI32(bytes, ref pos);
                    var index = ReadU32(bytes, ref pos);
                    var bg = ReadI32(bytes, ref pos);
                    var count = checked((int)ReadU32(bytes, ref pos));
                    var offsets = count == 0 ? [] : new uint[count];
                    for (var i = 0; i < count; i++) offsets[i] = ReadU32(bytes, ref pos);
                    list.Add(new BrowserGpuCommand(op, pass, HandleA: bg, U0: index, UIntArgs: offsets));
                    break;
                }
                case BrowserGpuOpcode.SetVertexBuffer:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        U0: ReadU32(bytes, ref pos),
                        HandleA: ReadI32(bytes, ref pos),
                        D0: ReadF64(bytes, ref pos),
                        D1: ReadF64(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.SetIndexBuffer:
                {
                    var pass = ReadI32(bytes, ref pos);
                    var buf = ReadI32(bytes, ref pos);
                    var fmt = bytes[pos++];
                    list.Add(new BrowserGpuCommand(op, pass, HandleA: buf, U0: fmt, D0: ReadF64(bytes, ref pos), D1: ReadF64(bytes, ref pos)));
                    break;
                }
                case BrowserGpuOpcode.SetViewport:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        F0: ReadF32(bytes, ref pos),
                        F1: ReadF32(bytes, ref pos),
                        F2: ReadF32(bytes, ref pos),
                        F3: ReadF32(bytes, ref pos),
                        F4: ReadF32(bytes, ref pos),
                        F5: ReadF32(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.SetScissorRect:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        U0: ReadU32(bytes, ref pos),
                        U1: ReadU32(bytes, ref pos),
                        U2: ReadU32(bytes, ref pos),
                        U3: ReadU32(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.SetBlendConstant:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        D0: ReadF64(bytes, ref pos),
                        D1: ReadF64(bytes, ref pos),
                        D2: ReadF64(bytes, ref pos),
                        D3: ReadF64(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.SetStencilReference:
                case BrowserGpuOpcode.BeginOcclusionQuery:
                    list.Add(new BrowserGpuCommand(op, ReadI32(bytes, ref pos), U0: ReadU32(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.Draw:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        U0: ReadU32(bytes, ref pos),
                        U1: ReadU32(bytes, ref pos),
                        U2: ReadU32(bytes, ref pos),
                        U3: ReadU32(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.DrawIndexed:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        U0: ReadU32(bytes, ref pos),
                        U1: ReadU32(bytes, ref pos),
                        U2: ReadU32(bytes, ref pos),
                        HandleA: ReadI32(bytes, ref pos),
                        U3: ReadU32(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.DrawIndirect:
                case BrowserGpuOpcode.DrawIndexedIndirect:
                case BrowserGpuOpcode.DispatchWorkgroupsIndirect:
                    list.Add(new BrowserGpuCommand(op, ReadI32(bytes, ref pos), HandleA: ReadI32(bytes, ref pos), D0: ReadF64(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.MultiDrawIndirect:
                case BrowserGpuOpcode.MultiDrawIndexedIndirect:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        HandleA: ReadI32(bytes, ref pos),
                        D0: ReadF64(bytes, ref pos),
                        U0: ReadU32(bytes, ref pos),
                        HandleB: ReadI32(bytes, ref pos),
                        D1: ReadF64(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.ExecuteBundles:
                {
                    var pass = ReadI32(bytes, ref pos);
                    var count = checked((int)ReadU32(bytes, ref pos));
                    var handles = count == 0 ? [] : new int[count];
                    for (var i = 0; i < count; i++) handles[i] = ReadI32(bytes, ref pos);
                    list.Add(new BrowserGpuCommand(op, pass, IntArgs: handles));
                    break;
                }
                case BrowserGpuOpcode.EndOcclusionQuery:
                case BrowserGpuOpcode.EndPass:
                case BrowserGpuOpcode.PopDebugGroup:
                    list.Add(new BrowserGpuCommand(op, ReadI32(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.DispatchWorkgroups:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        U0: ReadU32(bytes, ref pos),
                        U1: ReadU32(bytes, ref pos),
                        U2: ReadU32(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.CopyBufferToBuffer:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        HandleA: ReadI32(bytes, ref pos),
                        D0: ReadF64(bytes, ref pos),
                        HandleB: ReadI32(bytes, ref pos),
                        D1: ReadF64(bytes, ref pos),
                        D2: ReadF64(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.CopyBufferToTexture:
                case BrowserGpuOpcode.CopyTextureToBuffer:
                case BrowserGpuOpcode.CopyTextureToTexture:
                case BrowserGpuOpcode.PushDebugGroup:
                case BrowserGpuOpcode.InsertDebugMarker:
                case BrowserGpuOpcode.SetLabel:
                    list.Add(new BrowserGpuCommand(op, ReadI32(bytes, ref pos), Text: ReadUtf8(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.ClearBuffer:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        HandleA: ReadI32(bytes, ref pos),
                        D0: ReadF64(bytes, ref pos),
                        D1: ReadF64(bytes, ref pos)));
                    break;
                case BrowserGpuOpcode.ResolveQuerySet:
                    list.Add(new BrowserGpuCommand(
                        op,
                        ReadI32(bytes, ref pos),
                        HandleA: ReadI32(bytes, ref pos),
                        U0: ReadU32(bytes, ref pos),
                        U1: ReadU32(bytes, ref pos),
                        HandleB: ReadI32(bytes, ref pos),
                        D0: ReadF64(bytes, ref pos)));
                    break;
                default:
                    throw new InvalidDataException($"Unknown browser GPU opcode {(byte)op} at offset {pos - 1}.");
            }
        }
        return list;
    }

    // Rebuilds the JSON descriptor shape the browser side assembles from the binary pass layout.
    private static string ReadRenderPassJson(ReadOnlySpan<byte> b, ref int pos)
    {
        var buf = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteString("label", ReadUtf8(b, ref pos));
            w.WritePropertyName("colorAttachments");
            w.WriteStartArray();
            var count = ReadI32(b, ref pos);
            for (var i = 0; i < count; i++)
            {
                var view = ReadI32(b, ref pos);
                var resolve = ReadI32(b, ref pos);
                var depthSlice = ReadF64(b, ref pos);
                var load = b[pos++];
                var store = b[pos++];
                var hasClear = b[pos++] != 0;
                var (r, g, bl, a) = (ReadF64(b, ref pos), ReadF64(b, ref pos), ReadF64(b, ref pos), ReadF64(b, ref pos));
                if (view == 0) { w.WriteNullValue(); continue; }
                w.WriteStartObject();
                w.WriteNumber("view", view);
                if (resolve != 0) w.WriteNumber("resolveTarget", resolve);
                if (depthSlice >= 0) w.WriteNumber("depthSlice", (uint)depthSlice);
                w.WriteString("loadOp", s_loadOps[load]);
                w.WriteString("storeOp", s_storeOps[store]);
                if (hasClear)
                {
                    w.WritePropertyName("clearValue");
                    w.WriteStartObject();
                    w.WriteNumber("r", r);
                    w.WriteNumber("g", g);
                    w.WriteNumber("b", bl);
                    w.WriteNumber("a", a);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();

            var flags = b[pos++];
            var dsView = ReadI32(b, ref pos);
            var depthClear = ReadF32(b, ref pos);
            var (depthLoad, depthStore) = (b[pos++], b[pos++]);
            var stencilClear = ReadU32(b, ref pos);
            var (stencilLoad, stencilStore) = (b[pos++], b[pos++]);
            if ((flags & 1) != 0)
            {
                w.WritePropertyName("depthStencilAttachment");
                w.WriteStartObject();
                w.WriteNumber("view", dsView);
                if ((flags & 2) != 0) w.WriteNumber("depthClearValue", depthClear);
                if (depthLoad != 0) w.WriteString("depthLoadOp", s_loadOps[depthLoad]);
                if (depthStore != 0) w.WriteString("depthStoreOp", s_storeOps[depthStore]);
                w.WriteBoolean("depthReadOnly", (flags & 4) != 0);
                w.WriteNumber("stencilClearValue", stencilClear);
                if (stencilLoad != 0) w.WriteString("stencilLoadOp", s_loadOps[stencilLoad]);
                if (stencilStore != 0) w.WriteString("stencilStoreOp", s_storeOps[stencilStore]);
                w.WriteBoolean("stencilReadOnly", (flags & 8) != 0);
                w.WriteEndObject();
            }

            var occlusion = ReadI32(b, ref pos);
            if (occlusion != 0) w.WriteNumber("occlusionQuerySet", occlusion);
            ReadTimestampWritesJson(b, ref pos, w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    private static string ReadComputePassJson(ReadOnlySpan<byte> b, ref int pos)
    {
        var buf = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            var label = ReadUtf8(b, ref pos);
            if (label.Length > 0) w.WriteString("label", label);
            ReadTimestampWritesJson(b, ref pos, w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    private static void ReadTimestampWritesJson(ReadOnlySpan<byte> b, ref int pos, Utf8JsonWriter w)
    {
        var present = b[pos++] != 0;
        var querySet = ReadI32(b, ref pos);
        var begin = ReadF64(b, ref pos);
        var end = ReadF64(b, ref pos);
        if (!present) return;
        w.WritePropertyName("timestampWrites");
        w.WriteStartObject();
        w.WriteNumber("querySet", querySet);
        if (begin >= 0) w.WriteNumber("beginningOfPassWriteIndex", (uint)begin);
        if (end >= 0) w.WriteNumber("endOfPassWriteIndex", (uint)end);
        w.WriteEndObject();
    }

    private static readonly string[] s_loadOps = ["", "clear", "load"];
    private static readonly string[] s_storeOps = ["", "store", "discard"];

    // 0 = absent; the browser maps 1/2 back to the WebGPU strings.
    private static byte LoadOpCode(GpuLoadOp? op) => op switch { null => 0, GpuLoadOp.Load => 2, _ => 1 };
    private static byte StoreOpCode(GpuStoreOp? op) => op switch { null => 0, GpuStoreOp.Discard => 2, _ => 1 };

    // Fixed 21-byte block: present u8, querySet i32, begin f64, end f64 (-1 = unset).
    private void WriteTimestampWrites(GpuPassTimestampWrites? timestampWrites, Func<IGpuQuerySet, int> queryHandle)
    {
        var ts = timestampWrites.GetValueOrDefault();
        WriteU8(timestampWrites.HasValue ? (byte)1 : (byte)0);
        WriteI32(timestampWrites.HasValue ? queryHandle(ts.QuerySet) : 0);
        WriteF64(ts.BeginningOfPassWriteIndex ?? -1.0);
        WriteF64(ts.EndOfPassWriteIndex ?? -1.0);
    }

    private void WriteHandleOnlyOp(BrowserGpuOpcode op, int handle)
    {
        Ensure(5);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)op;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], handle);
        _length += 5;
    }

    private void WriteHandleStringOp(BrowserGpuOpcode op, int handle, string text)
    {
        WriteOp(op);
        WriteI32(handle);
        WriteUtf8(text);
    }

    private void WriteBufferOffsetOp(BrowserGpuOpcode op, int passHandle, int bufferHandle, double offset)
    {
        Ensure(17);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)op;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteInt32LittleEndian(s[5..], bufferHandle);
        BinaryPrimitives.WriteDoubleLittleEndian(s[9..], offset);
        _length += 17;
    }

    private void WriteMultiDrawOp(BrowserGpuOpcode op, int passHandle, int bufferHandle, double offset, uint maxCount, int countBufferHandle, double countOffset)
    {
        Ensure(33);
        var s = _buffer.AsSpan(_length);
        s[0] = (byte)op;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], passHandle);
        BinaryPrimitives.WriteInt32LittleEndian(s[5..], bufferHandle);
        BinaryPrimitives.WriteDoubleLittleEndian(s[9..], offset);
        BinaryPrimitives.WriteUInt32LittleEndian(s[17..], maxCount);
        BinaryPrimitives.WriteInt32LittleEndian(s[21..], countBufferHandle);
        BinaryPrimitives.WriteDoubleLittleEndian(s[25..], countOffset);
        _length += 33;
    }

    private void WriteOp(BrowserGpuOpcode op)
    {
        Ensure(1);
        _buffer[_length++] = (byte)op;
    }

    private void WriteI32(int value)
    {
        Ensure(4);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_length), value);
        _length += 4;
    }

    private void WriteU8(byte value)
    {
        Ensure(1);
        _buffer[_length++] = value;
    }

    private void WriteU32(uint value)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), value);
        _length += 4;
    }

    private void WriteF32(float value)
    {
        Ensure(4);
        BinaryPrimitives.WriteSingleLittleEndian(_buffer.AsSpan(_length), value);
        _length += 4;
    }

    private void WriteF64(double value)
    {
        Ensure(8);
        BinaryPrimitives.WriteDoubleLittleEndian(_buffer.AsSpan(_length), value);
        _length += 8;
    }

    private void WriteUtf8(string text)
    {
        var value = text ?? string.Empty;
        var byteCount = Encoding.UTF8.GetByteCount(value);
        Ensure(4 + byteCount);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_length), byteCount);
        _length += 4;
        if (byteCount > 0)
        {
            Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_length, byteCount));
            _length += byteCount;
        }
    }

    private void Ensure(int additional)
    {
        var needed = _length + additional;
        if (needed <= _buffer.Length) return;
        var next = _buffer.Length;
        while (next < needed) next *= 2;
        Array.Resize(ref _buffer, next);
    }

    private static int ReadI32(ReadOnlySpan<byte> b, ref int pos)
    {
        var v = BinaryPrimitives.ReadInt32LittleEndian(b[pos..]);
        pos += 4;
        return v;
    }

    private static uint ReadU32(ReadOnlySpan<byte> b, ref int pos)
    {
        var v = BinaryPrimitives.ReadUInt32LittleEndian(b[pos..]);
        pos += 4;
        return v;
    }

    private static float ReadF32(ReadOnlySpan<byte> b, ref int pos)
    {
        var v = BinaryPrimitives.ReadSingleLittleEndian(b[pos..]);
        pos += 4;
        return v;
    }

    private static double ReadF64(ReadOnlySpan<byte> b, ref int pos)
    {
        var v = BinaryPrimitives.ReadDoubleLittleEndian(b[pos..]);
        pos += 8;
        return v;
    }

    private static string ReadUtf8(ReadOnlySpan<byte> b, ref int pos)
    {
        var len = ReadI32(b, ref pos);
        if (len == 0) return string.Empty;
        var s = Encoding.UTF8.GetString(b.Slice(pos, len));
        pos += len;
        return s;
    }
}
