using System.Runtime.InteropServices;

namespace Icicle.Cli.Tests;

internal static class NativeLibraryFixture
{
    // The runtime ships a real native shared library matching the test process on all desktop hosts.
    public static byte[] Library() => File.ReadAllBytes(Path.Combine(
        RuntimeEnvironment.GetRuntimeDirectory(), Publish.SharedLibFileName("coreclr")));
}
