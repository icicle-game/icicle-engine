using System.Runtime.InteropServices;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class PathCaseTests
{
    [Fact]
    public void PathsIgnoreCaseOnWindowsAndMacOSOnly()
    {
        Assert.Equal(StringComparison.OrdinalIgnoreCase, PathCase.ComparisonOn(OSPlatform.Windows));
        Assert.Equal(StringComparison.OrdinalIgnoreCase, PathCase.ComparisonOn(OSPlatform.OSX));
        Assert.Equal(StringComparison.Ordinal, PathCase.ComparisonOn(OSPlatform.Linux));

        var ignored = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        Assert.Equal(ignored, PathCase.Comparer.Equals("/game/Src", "/game/src"));
        Assert.Equal(ignored, RootFs.IsWithin("/game/Src", "/game/src/Game.cs"));
    }
}
