using System.Runtime.InteropServices;

namespace Icicle.Native;

internal static class NativeLibSearch
{
    public static string PlatformFileName(string baseName)
    {
        if (OperatingSystem.IsWindows())
            return $"{baseName}.dll";
        if (OperatingSystem.IsMacOS())
            return $"lib{baseName}.dylib";
        return $"lib{baseName}.so";
    }

    public static string? ResolvePath(string baseName, string? envVar = null, string? legacyPackageDir = null)
    {
        if (!string.IsNullOrEmpty(envVar))
        {
            var fromEnv = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrEmpty(fromEnv) && File.Exists(fromEnv))
                return fromEnv;
        }

        var fileName = PlatformFileName(baseName);
        var baseDir = AppContext.BaseDirectory;
        var besideExe = Path.Combine(baseDir, fileName);
        if (File.Exists(besideExe))
            return besideExe;

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var nativeBuild = Path.Combine(dir.FullName, "native", "build", fileName);
            if (File.Exists(nativeBuild))
                return nativeBuild;

            var nativeRelease = Path.Combine(dir.FullName, "native", "build", "Release", fileName);
            if (File.Exists(nativeRelease))
                return nativeRelease;

            if (!string.IsNullOrEmpty(legacyPackageDir))
            {
                var legacy = Path.Combine(dir.FullName, "packages", legacyPackageDir, "native", "build", fileName);
                if (File.Exists(legacy))
                    return legacy;
            }
        }

        return null;
    }

    public static nint Load(string baseName, string? envVar = null, string? legacyPackageDir = null)
    {
        var path = ResolvePath(baseName, envVar, legacyPackageDir);
        if (path is not null && NativeLibrary.TryLoad(path, out var handle))
            return handle;
        if (NativeLibrary.TryLoad(PlatformFileName(baseName), out handle))
            return handle;
        throw new DllNotFoundException(
            $"Unable to locate native library '{PlatformFileName(baseName)}'. Set {envVar ?? "ICICLE_NATIVE_DIR"} or run scripts/build-native.sh.");
    }
}
