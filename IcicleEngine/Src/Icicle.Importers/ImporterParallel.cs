namespace Icicle.Importers;

/// <summary>Browser-Wasm-safe parallel loop helpers (runs sequentially on single-threaded runtimes).</summary>
internal static class ImporterParallel
{
    public static bool CanParallelize =>
        !OperatingSystem.IsBrowser()
        && System.Runtime.CompilerServices.RuntimeFeature.IsMultithreadingSupported
        && Environment.ProcessorCount > 1;

    public static void For(int fromInclusive, int toExclusive, Action<int> body)
    {
        if (CanParallelize && toExclusive - fromInclusive > 1)
        {
            Parallel.For(fromInclusive, toExclusive, body);
            return;
        }
        for (int i = fromInclusive; i < toExclusive; i++)
            body(i);
    }

    public static void For<TLocal>(
        int fromInclusive,
        int toExclusive,
        Func<TLocal> localInit,
        Func<int, TLocal, TLocal> body,
        Action<TLocal>? localFinally = null)
    {
        if (CanParallelize && toExclusive - fromInclusive > 1)
        {
            Parallel.For(
                fromInclusive,
                toExclusive,
                localInit,
                (i, _, local) => body(i, local),
                localFinally ?? (static _ => { }));
            return;
        }

        TLocal state = localInit();
        try
        {
            for (int i = fromInclusive; i < toExclusive; i++)
                state = body(i, state);
        }
        finally
        {
            localFinally?.Invoke(state);
        }
    }
}
