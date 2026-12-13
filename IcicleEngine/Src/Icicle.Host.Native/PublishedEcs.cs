using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>Launch options override the installation file, then player settings, for this launch only.</summary>
public static class PublishedEcs
{
    public static async ValueTask<EcsSettings> ResolveAsync(string directory, IHostStorage storage,
        string? executor = null, string? threads = null, CancellationToken ct = default)
    {
        if (executor != null || threads != null)
        {
            int? workers = CliFlagParser.ParseThreads(threads);
            return new(CliFlagParser.ParseExecutorMode(executor, workers) ?? ExecutorMode.Auto, workers);
        }
        string path = Path.Combine(directory, "runtime.toml");
        try
        {
            return EcsSettings.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return await EcsSettings.LoadAsync(storage, ct).ConfigureAwait(false);
        }
    }
}
