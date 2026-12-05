using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>Inspects PE/CLI headers to verify customer assemblies are strictly pure IL with no embedded native code or ReadyToRun images.</summary>
public static class PureIlInspector
{
    public static bool IsPureIl(byte[] peBytes, out string? reason)
    {
        if (peBytes is null || peBytes.Length < 64)
        {
            reason = "Assembly payload is empty or too small to be a valid PE image.";
            return false;
        }

        try
        {
            using var stream = new MemoryStream(peBytes, writable: false);
            using var reader = new PEReader(stream);
            if (!reader.HasMetadata || reader.PEHeaders.CorHeader is not { } cor)
            {
                reason = "Assembly does not contain a valid CLI metadata header.";
                return false;
            }
            if ((cor.Flags & CorFlags.ILOnly) == 0)
            {
                reason = "Assembly is not IL-only (contains native or mixed-mode code).";
                return false;
            }
            if (cor.ManagedNativeHeaderDirectory.Size != 0)
            {
                reason = "Assembly contains a ReadyToRun/precompiled native header; split patches require pure IL.";
                return false;
            }
            if (!reader.PEHeaders.IsDll)
            {
                reason = "Assembly image must be a class library DLL.";
                return false;
            }
            reason = null;
            return true;
        }
        catch (BadImageFormatException ex)
        {
            reason = $"Invalid PE/CLI image: {ex.Message}";
            return false;
        }
    }
}

/// <summary>A live split-mode game plugin loaded inside a collectible <see cref="AssemblyLoadContext"/>.</summary>
public sealed class LoadedSplitGame(IPlugin plugin, AssemblyLoadContext context, string entryAssembly) : IDisposable
{
    private int _disposed;

    public IPlugin Plugin { get; } = plugin;
    public AssemblyLoadContext Context { get; } = context;
    public string EntryAssembly { get; } = entryAssembly;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Context.Unload();
    }
}

/// <summary>Loads verified pure-IL customer assemblies from in-memory streams for split-mode published hosts.</summary>
public static class SplitGameLoader
{
    private sealed class MemorySplitLoadContext(
        IReadOnlyDictionary<string, byte[]> bySimpleName,
        string name) : AssemblyLoadContext(name, isCollectible: true)
    {
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Split-mode hosts disable trimming and retain engine APIs for verified pure-IL customer assemblies.")]
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var simple = assemblyName.Name;
            if (string.IsNullOrEmpty(simple))
                return null;
            if (bySimpleName.TryGetValue(simple, out var bytes))
                return LoadFromStream(new MemoryStream(bytes, writable: false));
            return null;
        }
    }

    /// <summary>Returns whether the current OS or host configuration forbids runtime JIT compilation.</summary>
    public static bool IsNoJitPlatform() =>
        OperatingSystem.IsIOS() || OperatingSystem.IsTvOS() || OperatingSystem.IsMacCatalyst();

    /// <summary>
    /// Validates every supplied assembly is strictly pure IL, enforces the no-JIT runtime guard when requested
    /// (or on iOS/tvOS/MacCatalyst), loads assemblies solely from memory into a collectible context, and instantiates <paramref name="entry"/>.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Split-mode hosts disable trimming and retain engine APIs for verified pure-IL customer assemblies.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Customer entry types are preserved inside unstripped pure-IL split assemblies.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Split-mode loader is invoked only by CoreCLR R2R/interpreter hosts, never NativeAOT single binaries.")]
    public static LoadedSplitGame Load(
        IReadOnlyDictionary<string, byte[]> assemblies,
        ContentGameEntry entry,
        bool noJit = false,
        Func<bool>? isDynamicCodeCompiled = null)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        ArgumentNullException.ThrowIfNull(entry);

        if (noJit || IsNoJitPlatform())
        {
            var checkCompiled = isDynamicCodeCompiled ?? IsDynamicCodeCompiledEffective;
            if (checkCompiled())
            {
                throw new InvalidOperationException(
                    "Split bundle requires no-JIT execution, but runtime dynamic code compilation is still enabled.");
            }
        }

        if (!AssetManifest.IsSafeAssemblyName(entry.Assembly))
            throw new InvalidDataException($"Invalid split game entry assembly \"{entry.Assembly}\".");
        if (!assemblies.ContainsKey(entry.Assembly))
            throw new InvalidDataException($"Split bundle is missing entry assembly \"{entry.Assembly}\".");

        var bySimpleName = new Dictionary<string, byte[]>(assemblies.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (fileName, bytes) in assemblies)
        {
            if (!AssetManifest.IsSafeAssemblyName(fileName))
                throw new InvalidDataException($"Invalid split assembly name \"{fileName}\".");
            if (!PureIlInspector.IsPureIl(bytes, out var reason))
                throw new InvalidDataException($"Rejected assembly \"{fileName}\": {reason}");
            var simple = Path.GetFileNameWithoutExtension(fileName);
            if (!bySimpleName.TryAdd(simple, bytes))
                throw new InvalidDataException($"Duplicate split assembly simple name \"{simple}\".");
        }

        var alc = new MemorySplitLoadContext(bySimpleName, $"icicle-split-{Path.GetFileNameWithoutExtension(entry.Assembly)}");
        try
        {
            var entrySimple = Path.GetFileNameWithoutExtension(entry.Assembly);
            var entryAsm = alc.LoadFromAssemblyName(new AssemblyName(entrySimple));
            var type = entryAsm.GetType(entry.Type, throwOnError: false, ignoreCase: false)
                ?? throw new InvalidDataException($"Entry type \"{entry.Type}\" was not found in \"{entry.Assembly}\".");

            IPlugin plugin = InstantiateEntry(type, entry.Member);
            return new LoadedSplitGame(plugin, alc, entry.Assembly);
        }
        catch
        {
            alc.Unload();
            throw;
        }
    }

    private static bool IsDynamicCodeCompiledEffective()
    {
        if (AppContext.TryGetSwitch("System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled", out var compiled) && !compiled)
            return false;
        if (AppContext.TryGetSwitch("System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", out var supported) && !supported)
            return false;
        return RuntimeFeature.IsDynamicCodeCompiled;
    }

    private static bool IsSameAssemblyAccessible(MethodBase method) =>
        method.IsPublic || method.IsAssembly || method.IsFamilyOrAssembly;

    private static bool IsSameAssemblyAccessibleType(Type type)
    {
        for (Type? cur = type; cur is not null; cur = cur.DeclaringType)
        {
            if (cur.IsNested)
            {
                if (!(cur.IsNestedPublic || cur.IsNestedAssembly || cur.IsNestedFamORAssem))
                    return false;
            }
        }
        return true;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Entry type resides in an unstripped pure-IL customer assembly.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "Entry type constructor is invoked only in split-mode hosts.")]
    private static IPlugin InstantiateEntry(Type type, string member)
    {
        if (!IsSameAssemblyAccessibleType(type))
            throw new InvalidDataException($"Entry type \"{type.FullName}\" is not accessible.");

        const BindingFlags AnyAccess = BindingFlags.Public | BindingFlags.NonPublic;
        object? instance;
        if (string.Equals(member, ".ctor", StringComparison.Ordinal))
        {
            var ctor = type.GetConstructor(AnyAccess | BindingFlags.Instance, Type.EmptyTypes);
            if (ctor is null || !IsSameAssemblyAccessible(ctor))
                throw new InvalidDataException($"Entry type \"{type.FullName}\" has no accessible parameterless constructor.");
            instance = ctor.Invoke(null);
        }
        else if (type.GetMethod(member, AnyAccess | BindingFlags.Static, Type.EmptyTypes) is { } method &&
                 IsSameAssemblyAccessible(method))
        {
            instance = method.Invoke(null, null);
        }
        else if (type.GetProperty(member, AnyAccess | BindingFlags.Static) is { GetMethod: { } getter } &&
                 IsSameAssemblyAccessible(getter) &&
                 getter.GetParameters().Length == 0)
        {
            instance = getter.Invoke(null, null);
        }
        else
        {
            throw new InvalidDataException($"Entry member \"{type.FullName}.{member}\" was not found.");
        }

        if (instance is not IPlugin plugin)
            throw new InvalidDataException($"Entry member \"{type.FullName}.{member}\" did not return an IPlugin instance.");
        return plugin;
    }
}
