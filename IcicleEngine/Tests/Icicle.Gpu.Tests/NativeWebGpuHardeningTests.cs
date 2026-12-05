using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.WebGpu.Native;

namespace Icicle.Gpu.Tests;

public sealed class NativeWebGpuUnitHardeningTests
{
    [Fact]
    public void DeviceCallbackStateDrainWithoutWantLostPreservesLostBit()
    {
        var state = new DeviceCallbackState();
        state.RecordError(WgpuErrorType.Validation, "validation-err");
        state.RecordLost(WgpuDeviceLostReason.Unknown, "adapter-reset");

        state.Drain(wantLost: false, out var errors1, out var lost1);
        Assert.NotNull(errors1);
        var err = Assert.Single(errors1!);
        Assert.Equal(GpuErrorType.Validation, err.Type);
        Assert.Equal("validation-err", err.Message);
        Assert.Null(lost1);
        Assert.True(state.HasPending);

        state.Drain(wantLost: true, out var errors2, out var lost2);
        Assert.Null(errors2);
        Assert.NotNull(lost2);
        Assert.Equal(GpuDeviceLostReason.Unknown, lost2!.Reason);
        Assert.Equal("adapter-reset", lost2.Message);
        Assert.False(state.HasPending);
    }

    [Fact]
    public void ClassifyAcquireStatus_DrainsPendingDeviceLostBeforeClassifyingSameFrameFailure()
    {
        var state = new DeviceCallbackState();
        using var device = new NativeGpuDevice(
            handle: 0,
            adapterHandle: 0,
            callbackState: state,
            callbackGcHandle: default,
            queueHandle: 0,
            timestampPeriod: 1.0,
            features: [],
            limits: new GpuLimits(),
            info: new GpuAdapterInfo(),
            label: "same-frame-lost-test");

        Assert.Equal(
            GpuSurfaceAcquireStatus.Lost,
            NativeCanvasContext.ClassifyAcquireStatus(WgpuSurfaceGetCurrentTextureStatus.Lost, device));

        state.RecordLost(WgpuDeviceLostReason.Unknown, "adapter-reset-same-frame");
        Assert.False(device.Lost.IsCompleted);

        var status = NativeCanvasContext.ClassifyAcquireStatus(WgpuSurfaceGetCurrentTextureStatus.Lost, device);
        Assert.Equal(GpuSurfaceAcquireStatus.DeviceLost, status);
        Assert.True(device.Lost.IsCompleted);
        Assert.Equal(
            GpuSurfaceAcquireStatus.SuccessOptimal,
            NativeCanvasContext.ClassifyAcquireStatus(WgpuSurfaceGetCurrentTextureStatus.SuccessOptimal, device));
    }

    [Fact]
    public async Task NativeMappedMemoryInvalidateThrowsAndNeverReturnsTornLength()
    {
        const int ByteCount = 64;
        var raw = Alloc(ByteCount);
        try
        {
            for (var iter = 0; iter < 500; iter++)
            {
                var mem = CreateMappedMemory(raw, ByteCount);
                using var go = new ManualResetEventSlim(false);
                var tornLength = 0;
                var badPinRange = 0;

                var reader = Task.Run(() =>
                {
                    go.Wait();
                    for (var i = 0; i < 64; i++)
                    {
                        try
                        {
                            if (mem.GetSpan().Length != ByteCount)
                                Interlocked.Increment(ref tornLength);
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }

                        try
                        {
                            using var pin = mem.Pin(ByteCount - 1);
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                            Interlocked.Increment(ref badPinRange);
                            break;
                        }
                    }
                });

                go.Set();
                Thread.SpinWait(iter & 15);
                mem.Invalidate();
                await reader;

                Assert.Equal(0, tornLength);
                Assert.Equal(0, badPinRange);
                Assert.Throws<ObjectDisposedException>(() => _ = mem.GetSpan());
                Assert.Throws<ObjectDisposedException>(() => _ = mem.Pin(0));
            }
        }
        finally
        {
            Free(raw);
        }

        static unsafe nint Alloc(int bytes) => (nint)NativeMemory.Alloc((nuint)bytes);
        static unsafe void Free(nint ptr) => NativeMemory.Free((void*)ptr);
        static unsafe NativeMappedMemory CreateMappedMemory(nint ptr, int bytes) => new((void*)ptr, bytes);
    }
}

[Collection("LlvmpipeGpu")]
public sealed class NativeWebGpuHardeningTests
{
    [Fact]
    public async Task MapAsyncOutOfBoundsAndOverflowDoesNotStickPending()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        using var device = await adapter!.RequestDeviceAsync();
        using var buffer = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "map-bounds",
            Size = 64,
            Usage = GpuBufferUsage.MapRead | GpuBufferUsage.CopyDst,
        });

        await Assert.ThrowsAsync<GpuException>(() => buffer.MapAsync(GpuMapMode.Read, offset: 65));
        Assert.Equal(GpuBufferMapState.Unmapped, buffer.MapState);

        await Assert.ThrowsAsync<GpuException>(() => buffer.MapAsync(GpuMapMode.Read, offset: 32, size: 40));
        Assert.Equal(GpuBufferMapState.Unmapped, buffer.MapState);

        await Assert.ThrowsAsync<GpuException>(() => buffer.MapAsync(GpuMapMode.Read, offset: 16, size: ulong.MaxValue));
        Assert.Equal(GpuBufferMapState.Unmapped, buffer.MapState);

        await buffer.MapAsync(GpuMapMode.Read, offset: 0, size: 64);
        Assert.Equal(GpuBufferMapState.Mapped, buffer.MapState);
        Assert.Equal(64, buffer.GetMappedRange().Length);
        Assert.Throws<GpuException>(() => _ = buffer.GetMappedRange(offset: 65));
        Assert.Throws<GpuException>(() => _ = buffer.GetMappedRange(offset: 16, size: ulong.MaxValue));

        var mappedMemory = buffer.GetMappedMemory(0, 64);
        Assert.Equal(64, mappedMemory.Length);
        buffer.Unmap();
        Assert.Equal(GpuBufferMapState.Unmapped, buffer.MapState);
        Assert.Throws<ObjectDisposedException>(() => _ = mappedMemory.Span);
    }

    [Fact]
    public async Task DisposedDeviceEncoderAndPassHandlesDoNotCrash()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var adapter = await gpu.RequestAdapterAsync();
        Assert.NotNull(adapter);
        var device = await adapter!.RequestDeviceAsync();

        // Capture a live texture/buffer/encoder/passes, then dispose the device and exercise every Create*/recording path.
        var tex = device.CreateTexture(new GpuTextureDescriptor
        {
            Label = "rt",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });
        var view = tex.CreateView();
        var liveBuf = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "buf",
            Size = 64,
            Usage = GpuBufferUsage.Vertex | GpuBufferUsage.Index | GpuBufferUsage.Indirect | GpuBufferUsage.CopySrc | GpuBufferUsage.CopyDst,
        });
        var liveQs = device.CreateQuerySet(new GpuQuerySetDescriptor { Label = "qs", Type = GpuQueryType.Occlusion, Count = 1 });

        var enc = (INativeGpuCommandEncoder)device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "enc" });
        var cPass = enc.BeginComputePass(new GpuComputePassDescriptor { Label = "cp" });
        cPass.Dispose();
        cPass.DispatchWorkgroups(1);
        cPass.DispatchWorkgroupsIndirect(liveBuf, 0);
        cPass.End();

        var rPass = enc.BeginRenderPass(new GpuRenderPassDescriptor
        {
            Label = "rp",
            ColorAttachments = [new GpuRenderPassColorAttachment { View = view, LoadOp = GpuLoadOp.Clear, StoreOp = GpuStoreOp.Store }],
        });
        rPass.Dispose();
        rPass.SetVertexBuffer(0, liveBuf);
        rPass.SetIndexBuffer(liveBuf, GpuIndexFormat.Uint16);
        rPass.SetViewport(0, 0, 4, 4, 0, 1);
        rPass.SetScissorRect(0, 0, 4, 4);
        rPass.SetBlendConstant(new GpuColor(0, 0, 0, 1));
        rPass.SetStencilReference(1);
        rPass.Draw(3);
        rPass.DrawIndexed(3);
        rPass.DrawIndirect(liveBuf, 0);
        rPass.DrawIndexedIndirect(liveBuf, 0);
        rPass.MultiDrawIndirect(liveBuf, 0, 1);
        rPass.MultiDrawIndirect(liveBuf, 0, 1, liveBuf, 0);
        rPass.MultiDrawIndexedIndirect(liveBuf, 0, 1);
        rPass.MultiDrawIndexedIndirect(liveBuf, 0, 1, liveBuf, 0);
        rPass.BeginOcclusionQuery(0);
        rPass.EndOcclusionQuery();
        rPass.End();

        enc.Dispose();
        enc.CopyBufferToBuffer(liveBuf, 0, liveBuf, 0, 4);
        enc.CopyBufferToTexture(new GpuTexelCopyBufferInfo { Buffer = liveBuf }, new GpuTexelCopyTextureInfo { Texture = tex }, new GpuExtent3D(1, 1));
        enc.CopyTextureToBuffer(new GpuTexelCopyTextureInfo { Texture = tex }, new GpuTexelCopyBufferInfo { Buffer = liveBuf }, new GpuExtent3D(1, 1));
        enc.CopyTextureToTexture(new GpuTexelCopyTextureInfo { Texture = tex }, new GpuTexelCopyTextureInfo { Texture = tex }, new GpuExtent3D(1, 1));
        enc.ClearBuffer(liveBuf);
        enc.ResolveQuerySet(liveQs, 0, 1, liveBuf, 0);
        enc.TransitionTextures([tex], [tex]);
        enc.PushDebugGroup("g");
        enc.InsertDebugMarker("m");
        enc.PopDebugGroup();
        using var nullCb = enc.Finish();
        device.Queue.Submit([nullCb]);

        var rbe = device.CreateRenderBundleEncoder(new GpuRenderBundleEncoderDescriptor
        {
            Label = "rbe",
            ColorFormats = [GpuTextureFormat.Rgba8Unorm],
        });
        rbe.Dispose();
        rbe.SetVertexBuffer(0, liveBuf);
        rbe.SetIndexBuffer(liveBuf, GpuIndexFormat.Uint16);
        rbe.Draw(3);
        rbe.DrawIndexed(3);
        using var nullBundle = rbe.Finish();

        // Dispose device itself, then verify all Create* methods return inert handle-0 objects cleanly.
        liveQs.Dispose();
        liveBuf.Dispose();
        tex.Dispose();
        device.Dispose();

        using var b0 = device.CreateBuffer(new GpuBufferDescriptor { Label = "b0", Size = 16, Usage = GpuBufferUsage.Uniform, MappedAtCreation = true });
        Assert.Equal(GpuBufferMapState.Unmapped, b0.MapState);
        Assert.Throws<GpuException>(() => _ = b0.GetMappedRange());
        using var t0 = device.CreateTexture(new GpuTextureDescriptor { Label = "t0", Size = new(2, 2), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.TextureBinding });
        using var s0 = device.CreateSampler();
        using var bgl0 = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor { Label = "bgl0", Entries = [] });
        using var pl0 = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { Label = "pl0", BindGroupLayouts = [bgl0] });
        using var bg0 = device.CreateBindGroup(new GpuBindGroupDescriptor { Label = "bg0", Layout = bgl0, Entries = [] });
        using var sm0 = device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "sm0", Code = "" });
        using var cp0 = device.CreateComputePipeline(new GpuComputePipelineDescriptor { Label = "cp0", Layout = pl0, Compute = new GpuProgrammableStage { Module = sm0, EntryPoint = "main" } });
        using var rp0 = device.CreateRenderPipeline(new GpuRenderPipelineDescriptor { Label = "rp0", Layout = pl0, Vertex = new GpuVertexState { Module = sm0, EntryPoint = "vs" } });
        using var q0 = device.CreateQuerySet(new GpuQuerySetDescriptor { Label = "q0", Type = GpuQueryType.Occlusion, Count = 1 });
        using var enc0 = device.CreateCommandEncoder();
        using var cpEnc0 = enc0.BeginComputePass();
        cpEnc0.SetPipeline(cp0);
        cpEnc0.SetBindGroup(0, bg0);
        cpEnc0.End();
        using var rpEnc0 = enc0.BeginRenderPass(new GpuRenderPassDescriptor { Label = "rp0", ColorAttachments = [] });
        rpEnc0.SetPipeline(rp0);
        rpEnc0.SetBindGroup(0, bg0);
        rpEnc0.ExecuteBundles([nullBundle]);
        rpEnc0.End();
        using var rbe0 = device.CreateRenderBundleEncoder(new GpuRenderBundleEncoderDescriptor { Label = "rbe0", ColorFormats = [GpuTextureFormat.Rgba8Unorm] });
        rbe0.SetPipeline(rp0);
        rbe0.SetBindGroup(0, bg0);
        using var rb0 = rbe0.Finish();
        device.Queue.WriteBuffer(b0, 0, [1, 2, 3, 4]);
        device.Queue.WriteTexture(new GpuTexelCopyTextureInfo { Texture = t0 }, [1, 2, 3, 4], default, new GpuExtent3D(1, 1));
    }
}
