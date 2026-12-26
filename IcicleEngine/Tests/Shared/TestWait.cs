using System.Runtime.CompilerServices;

namespace Icicle.Tests;

internal static class TestWait
{
    // Only so that a test that will never pass ends: a loaded machine must not reach it.
    private const int GiveUpMs = 60_000;

    /// <summary>Waits until <paramref name="condition"/> holds, looking again and again.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        var giveUp = Environment.TickCount64 + GiveUpMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= giveUp) throw new TimeoutException($"Still not true after {GiveUpMs / 1000} s: {what}");
            await Task.Delay(2);
        }
    }
}
