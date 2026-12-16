using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Tests;

/// <summary>
/// A Game Plugin whose Update System can hold one Step open, and whose <c>test.write</c> Inspection Method replies
/// with the thread it ran on.
/// </summary>
internal sealed class StepGate
{
    private readonly ManualResetEventSlim _release = new();
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _armed;
    private int _stepThread;

    public StepGate()
    {
        var write = InspectionMethodDefinition.DefineSync(
            "test.write",
            "Replies with the thread it ran on.",
            InspectionEffect.Write,
            JsonSchemaValidator.EmptyObjectSchema(),
            JsonSchemaValidator.OpenObjectSchema(),
            (_, _) => new JsonObject { ["thread"] = Environment.CurrentManagedThreadId });
        var hold = SystemDefinition.Define("test.hold", _ =>
        {
            Volatile.Write(ref _stepThread, Environment.CurrentManagedThreadId);
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;
            _entered.TrySetResult();
            _release.Wait();
        });
        Plugin = new PluginDefinition(
            "test.gate",
            register: [write],
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [hold]));
    }

    public PluginDefinition Plugin { get; }

    /// <summary>
    /// Holds the next Step of a running App open, sends <c>test.write</c> through <paramref name="send"/> meanwhile,
    /// and asserts that the write waits for the Step to end and then runs on the thread that ran it.
    /// </summary>
    public async Task WriteMidStepAsync(ProtocolSend send, CancellationToken ct)
    {
        Volatile.Write(ref _armed, 1);
        try
        {
            await _entered.Task.WaitAsync(ct);
            var reply = new ProtocolClient(send).CallAsync("test.write", new JsonObject(), ct);
            // A request handled now would meet the App in the middle of its Step.
            Assert.NotSame(reply, await Task.WhenAny(reply, Task.Delay(500, ct)));
            _release.Set();
            Assert.Equal(Volatile.Read(ref _stepThread), (await reply)!["thread"]!.GetValue<int>());
        }
        finally
        {
            _release.Set();
        }
    }
}
