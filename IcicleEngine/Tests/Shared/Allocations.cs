namespace Icicle.Tests;

/// <summary>Measures managed heap bytes allocated on the calling thread.</summary>
internal static class Allocations
{
    /// <summary>
    /// Runs <paramref name="action"/> once to warm up, then <paramref name="runs"/> more times, and returns the
    /// fewest bytes any measured run allocated. A one-off runtime or GC bookkeeping blip on a single run is not
    /// counted, while an allocation the code makes on every run still is.
    /// </summary>
    public static long Measure(Action action, int runs = 5)
    {
        action();
        var min = long.MaxValue;
        for (var i = 0; i < runs; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            action();
            min = Math.Min(min, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return min;
    }
}
