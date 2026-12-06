using Icicle.Native;

namespace Icicle.Physics.Tests;

public sealed class NativeLibSearchTests
{
    [Fact]
    public void EnvOverrideNamingMissingFile_ThrowsInsteadOfLoadingAnotherCopy()
    {
        const string envVar = "ICICLE_TEST_MISSING_JOLT_LIB";
        var missing = Path.Combine(Path.GetTempPath(), "icicle-missing-native", NativeLibSearch.PlatformFileName("icicle_jolt"));
        Environment.SetEnvironmentVariable(envVar, missing);
        try
        {
            var load = Assert.Throws<DllNotFoundException>(() => NativeLibSearch.Load("icicle_jolt", envVar));
            Assert.Contains(envVar, load.Message, StringComparison.Ordinal);
            Assert.Contains(missing, load.Message, StringComparison.Ordinal);
            Assert.Throws<DllNotFoundException>(() => NativeLibSearch.ResolvePath("icicle_jolt", envVar));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
        }
    }
}
