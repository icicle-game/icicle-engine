using System.Collections.Concurrent;
using System.Reflection;
using Icicle.Gpu;
using Icicle.WebGpu.Native;
using Xunit.Sdk;

[assembly: Icicle.Tests.GpuErrorGuard]

namespace Icicle.Tests;

/// <summary>
/// Fails the test during which a native device reported an uncaptured error, whether the test or the product code it runs
/// made that device. A test that provokes an error on purpose claims it with <see cref="TakeErrors"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class GpuErrorGuardAttribute : BeforeAfterTestAttribute
{
    // Flows from the test into the tasks and threads it starts, so tests running side by side keep their errors apart.
    private static readonly AsyncLocal<GpuErrorGuardAttribute?> Current = new();
    private readonly ConcurrentQueue<NativeGpuDevice> _devices = new();
    private readonly ConcurrentQueue<GpuError> _errors = new();

    static GpuErrorGuardAttribute() => NativeWebGpu.DeviceCreated += static device =>
    {
        var guard = Current.Value ?? throw new InvalidOperationException("A GPU device was made outside a running test, so no test would answer for its errors.");
        guard._devices.Enqueue(device);
        device.UncapturedError += guard._errors.Enqueue;
    };

    /// <summary>Removes and returns the errors this test's devices reported so far; the ones after it still fail the test.</summary>
    public static IReadOnlyList<GpuError> TakeErrors() =>
        (Current.Value ?? throw new InvalidOperationException("No test is running.")).Take();

    public override void Before(MethodInfo methodUnderTest) => Current.Value = this;

    public override void After(MethodInfo methodUnderTest)
    {
        var errors = Take();
        if (errors.Count > 0)
            Assert.Fail($"{errors.Count} uncaptured GPU error(s):\n{string.Join('\n', errors.Select(static e => $"{e.Type}: {e.Message}"))}");
    }

    private List<GpuError> Take()
    {
        // Delivers what a device recorded after its last submit.
        foreach (var device in _devices) device.Poll();
        var taken = new List<GpuError>();
        while (_errors.TryDequeue(out var error)) taken.Add(error);
        return taken;
    }
}
