using System.Runtime.InteropServices;

namespace Icicle.Host.Native;

/// <summary>Whether two paths that differ only in case name the same file: on Windows and macOS they do.</summary>
public static class PathCase
{
    public static StringComparison Comparison { get; } = ComparisonOn(
        OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux);

    public static StringComparer Comparer { get; } = StringComparer.FromComparison(Comparison);

    public static StringComparison ComparisonOn(OSPlatform platform) =>
        platform == OSPlatform.Windows || platform == OSPlatform.OSX ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
