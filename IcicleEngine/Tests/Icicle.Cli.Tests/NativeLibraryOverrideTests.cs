namespace Icicle.Cli.Tests;

[CollectionDefinition(nameof(NativeLibraryOverrideTests), DisableParallelization = true)]
public sealed class NativeLibraryOverrideCollection;

// Runs alone: it sets a process-wide native library override that other publish and physics tests read.
[Collection(nameof(NativeLibraryOverrideTests))]
public sealed class NativeLibraryOverrideTests
{
    [Fact]
    public void PublishFailsWhenNativeLibraryOverrideNamesMissingFile()
    {
        var nativeDir = Directory.CreateTempSubdirectory("icicle-native-").FullName;
        var missing = Path.Combine(nativeDir, "missing", Publish.SharedLibFileName("icicle_text"));
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text" })
            File.WriteAllBytes(Path.Combine(nativeDir, Publish.SharedLibFileName(lib)), [1, 2, 3, 4]);
        var previous = Environment.GetEnvironmentVariable("ICICLE_TEXT_LIB");
        Environment.SetEnvironmentVariable("ICICLE_TEXT_LIB", missing);
        try
        {
            var ex = Assert.Throws<DllNotFoundException>(() => Publish.FindNativeLibraries(new PublishFeatures([]), nativeBuildDir: nativeDir));
            Assert.Contains("ICICLE_TEXT_LIB", ex.Message, StringComparison.Ordinal);
            Assert.Contains(missing, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ICICLE_TEXT_LIB", previous);
            Directory.Delete(nativeDir, recursive: true);
        }
    }
}
