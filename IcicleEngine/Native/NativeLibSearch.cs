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

    /// <summary>
    /// Returns the library file named by <paramref name="envVar"/> (a file, or a directory holding it), or null when
    /// the variable is unset. A set variable that names no file throws: an explicit override never falls back to another copy.
    /// </summary>
    public static string? EnvOverridePath(string baseName, string envVar, string? fileName = null)
    {
        var fromEnv = Environment.GetEnvironmentVariable(envVar);
        if (string.IsNullOrEmpty(fromEnv))
            return null;
        var path = Directory.Exists(fromEnv) ? Path.Combine(fromEnv, fileName ?? PlatformFileName(baseName)) : fromEnv;
        if (File.Exists(path))
            return path;
        throw new DllNotFoundException($"{envVar} is set to '{fromEnv}', but native library '{path}' does not exist.");
    }

    public static string? ResolvePath(string baseName, string envVar)
    {
        var fromEnv = EnvOverridePath(baseName, envVar);
        if (fromEnv is not null)
            return fromEnv;

        var fileName = PlatformFileName(baseName);
        var baseDir = AppContext.BaseDirectory;
        var besideExe = Path.Combine(baseDir, fileName);
        if (File.Exists(besideExe))
            return besideExe;

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var nativeBuild = Path.Combine(dir.FullName, "Native", "Build", fileName);
            if (File.Exists(nativeBuild))
                return nativeBuild;

            var nativeRelease = Path.Combine(dir.FullName, "Native", "Build", "Release", fileName);
            if (File.Exists(nativeRelease))
                return nativeRelease;
        }

        return null;
    }

    public static nint Load(string baseName, string envVar)
    {
        if (OperatingSystem.IsIOS()) return NativeLibrary.GetMainProgramHandle();
        if (OperatingSystem.IsAndroid()) return NativeLibrary.Load(PlatformFileName(baseName));
        var fromEnv = EnvOverridePath(baseName, envVar);
        if (fromEnv is not null)
            return NativeLibrary.Load(fromEnv);

        var path = ResolvePath(baseName, envVar);
        if (path is not null && NativeLibrary.TryLoad(path, out var handle))
            return handle;
        if (NativeLibrary.TryLoad(PlatformFileName(baseName), out handle))
            return handle;
        throw new DllNotFoundException(
            $"Unable to locate native library '{PlatformFileName(baseName)}'. Set {envVar} or run IcicleEngine/Scripts/BuildNative.sh.");
    }
}
