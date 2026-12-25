using Icicle.Gpu;
using Icicle.WebGpu.Native;
using Xunit.Sdk;

namespace Icicle.Gpu.Tests;

[Collection("LlvmpipeGpu")]
public sealed class GpuErrorGuardTests
{
    private static async Task<IGpuDevice> MakeDeviceAsync(IGpu gpu)
    {
        using var adapter = await gpu.RequestAdapterAsync();
        return await adapter!.RequestDeviceAsync();
    }

    // WebGPU accepts no queue writes to a depth texture.
    private static void WriteDepthFromTheCpu(IGpuDevice device)
    {
        using var depth = device.CreateTexture(new GpuTextureDescriptor
        {
            Label = "depth",
            Format = GpuTextureFormat.Depth32Float,
            Size = new GpuExtent3D(1, 1, 1),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
        });
        device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo { Texture = depth },
            new byte[4],
            new GpuTexelCopyBufferLayout { BytesPerRow = 4, RowsPerImage = 1 },
            new GpuExtent3D(1, 1, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUncapturedErrorFailsTheTestWhoseDeviceReportedIt(bool deviceMadeOnAnotherThread)
    {
        var guard = new GpuErrorGuardAttribute();
        guard.Before(null!);
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        IGpuDevice? made = null;
        if (deviceMadeOnAnotherThread)
        {
            var thread = new Thread(() => made = MakeDeviceAsync(gpu).GetAwaiter().GetResult());
            thread.Start();
            thread.Join();
        }
        using var device = made ?? await MakeDeviceAsync(gpu);

        guard.After(null!);
        WriteDepthFromTheCpu(device);

        var failure = Assert.Throws<FailException>(() => guard.After(null!));
        Assert.Contains("Depth32Float", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClaimedErrorsPassButLaterOnesStillFailTheTest()
    {
        var guard = new GpuErrorGuardAttribute();
        guard.Before(null!);
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var device = await MakeDeviceAsync(gpu);

        WriteDepthFromTheCpu(device);
        Assert.Equal(GpuErrorType.Validation, Assert.Single(GpuErrorGuardAttribute.TakeErrors()).Type);
        guard.After(null!);

        WriteDepthFromTheCpu(device);
        Assert.Throws<FailException>(() => guard.After(null!));
    }

    [Fact]
    public async Task ADestroyedDeviceReportsTheErrorsBeforeItsEndButNoneAfter()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var device = await MakeDeviceAsync(gpu);
        using var mapped = device.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "mapped",
            Size = 16,
            Usage = GpuBufferUsage.CopySrc,
            MappedAtCreation = true,
        });

        WriteDepthFromTheCpu(device);
        device.Destroy();
        // What a readback does when it finishes while the device goes away.
        mapped.Unmap();

        Assert.Contains("Depth32Float", Assert.Single(GpuErrorGuardAttribute.TakeErrors()).Message, StringComparison.Ordinal);
    }
}
