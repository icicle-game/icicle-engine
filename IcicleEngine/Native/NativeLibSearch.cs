using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Icicle.Native;

internal static class NativeLibSearch
{
    internal const DllImportSearchPath SafeSearchPath =
        DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories;

    // Standalone NativeAOT builds must never walk ancestor directories looking for dev artifacts.
    internal static bool AllowDevAncestorProbe => RuntimeFeature.IsDynamicCodeSupported;

    public static string PlatformFileName(string baseName)
    {
        if (OperatingSystem.IsWindows())
            return $"{baseName}.dll";
        if (OperatingSystem.IsMacOS())
            return $"lib{baseName}.dylib";
        return $"lib{baseName}.so";
    }

    internal static string? TryResolveEnvPath(string? fromEnv, string fileName, bool allowDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(fromEnv) || !Path.IsPathFullyQualified(fromEnv))
            return null;
        var candidate = allowDirectory && Directory.Exists(fromEnv)
            ? Path.Combine(fromEnv, fileName)
            : fromEnv;
        return File.Exists(candidate) ? candidate : null;
    }

    public static string? ResolvePath(string baseName, string? envVar = null) =>
        ResolvePath(baseName, envVar, AppContext.BaseDirectory, AllowDevAncestorProbe);

    internal static string? ResolvePath(
        string baseName,
        string? envVar,
        string baseDir,
        bool allowDevAncestorProbe,
        bool includeRidNative = false,
        bool allowEnvDirectory = false)
    {
        var fileName = PlatformFileName(baseName);
        if (!string.IsNullOrEmpty(envVar))
        {
            var fromEnv = TryResolveEnvPath(Environment.GetEnvironmentVariable(envVar), fileName, allowEnvDirectory);
            if (fromEnv is not null)
                return fromEnv;
        }

        if (string.IsNullOrEmpty(baseDir))
            return null;

        var besideExe = Path.Combine(baseDir, fileName);
        if (File.Exists(besideExe))
            return besideExe;

        if (includeRidNative)
        {
            var ridPath = Path.Combine(baseDir, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", fileName);
            if (File.Exists(ridPath))
                return ridPath;
        }

        if (!allowDevAncestorProbe)
            return null;

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var nativeBuild = Path.Combine(dir.FullName, "Native", "Build", fileName);
            if (File.Exists(nativeBuild))
                return nativeBuild;

            var nativeRelease = Path.Combine(dir.FullName, "Native", "Build", "Release", fileName);
            if (File.Exists(nativeRelease))
                return nativeRelease;

            var engineBuild = Path.Combine(dir.FullName, "IcicleEngine", "Native", "Build", fileName);
            if (File.Exists(engineBuild))
                return engineBuild;

            var engineRelease = Path.Combine(dir.FullName, "IcicleEngine", "Native", "Build", "Release", fileName);
            if (File.Exists(engineRelease))
                return engineRelease;
        }

        return null;
    }

    public static nint Load(string baseName, string? envVar = null) =>
        Load(baseName, envVar, typeof(NativeLibSearch).Assembly);

    internal static nint Load(
        string baseName,
        string? envVar,
        Assembly assembly,
        bool includeRidNative = false,
        bool allowEnvDirectory = false)
    {
        var fileName = PlatformFileName(baseName);
        var path = ResolvePath(baseName, envVar, AppContext.BaseDirectory, AllowDevAncestorProbe, includeRidNative, allowEnvDirectory);
        if (path is not null && NativeLibrary.TryLoad(path, out var handle))
            return handle;
        if (NativeLibrary.TryLoad(fileName, assembly, SafeSearchPath, out handle))
            return handle;
        throw new DllNotFoundException(
            $"Unable to locate native library '{fileName}'. Set {envVar ?? "ICICLE_NATIVE_DIR"} or run IcicleEngine/Scripts/BuildNative.sh.");
    }
}
