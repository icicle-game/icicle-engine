using Icicle.Core;

namespace Icicle.Tests;

/// <summary>
/// Measures what one System of an App allocates in a Step. <see cref="After"/> goes before all other Plugins and <see cref="Before"/> behind them:
/// Systems run in the order of their registration where nothing else orders them, so none gets between the two and the one they measure.
/// The App has to use the single executor.
/// </summary>
internal sealed class SystemAllocations
{
    private long _start;
    private long _fewest = long.MaxValue;

    public SystemAllocations(string system, string on)
    {
        Before = new PluginDefinition($"test.before.{system}", register: [SystemDefinition.Define($"test.before.{system}", _ => _start = GC.GetAllocatedBytesForCurrentThread(), pinned: true, on: on, before: [system])]);
        After = new PluginDefinition($"test.after.{system}", register: [SystemDefinition.Define($"test.after.{system}", _ => _fewest = Math.Min(_fewest, GC.GetAllocatedBytesForCurrentThread() - _start), pinned: true, on: on, after: [system])]);
    }

    public PluginDefinition Before { get; }
    public PluginDefinition After { get; }

    /// <summary>The fewest bytes that it allocated in one of 30 Steps.</summary>
    public long Of(App app)
    {
        for (var i = 0; i < 30; i++) app.Step(1.0 / 60);
        return _fewest;
    }
}
