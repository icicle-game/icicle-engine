using System.Diagnostics.CodeAnalysis;

namespace Icicle.Host.Native;

/// <summary>The assemblies of the engine. What a user calls <c>Icicle.Something</c> is none of them.</summary>
internal static class EngineAssemblies
{
    /// <summary>Where each is, by its name: beside the running program.</summary>
    public static IReadOnlyDictionary<string, string> Files { get; } = Find();

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "A program that is one file has none beside it, and compiles no Game.")]
    private static Dictionary<string, string> Find()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(typeof(EngineAssemblies).Assembly.Location) })
        {
            if (string.IsNullOrEmpty(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "Icicle.*.dll"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)) files.TryAdd(name, file);
            }
        }
        return files;
    }
}
