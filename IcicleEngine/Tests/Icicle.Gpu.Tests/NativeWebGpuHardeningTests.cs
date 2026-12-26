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
}
