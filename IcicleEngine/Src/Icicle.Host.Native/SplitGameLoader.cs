using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>A live split-mode game plugin loaded inside a collectible <see cref="AssemblyLoadContext"/>.</summary>
public sealed class LoadedSplitGame(Func<IPlugin> create, AssemblyLoadContext context, string entryAssembly) : IDisposable
{
    private int _disposed;
    // Made at once, so that an entry that cannot be used is refused when the Game is loaded.
    private IPlugin? _first = create();

    /// <summary>Makes the Plugin of the Game, once for each start.</summary>
    public IPlugin CreatePlugin() => Interlocked.Exchange(ref _first, null) ?? create();
    public AssemblyLoadContext Context { get; } = context;
    public string EntryAssembly { get; } = entryAssembly;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Context.Unload();
    }
}

/// <summary>Loads customer assemblies from in-memory streams for split-mode published hosts.</summary>
public static class SplitGameLoader
{
    private sealed class MemorySplitLoadContext(
        IReadOnlyDictionary<string, byte[]> bySimpleName,
        string name) : AssemblyLoadContext(name, isCollectible: true)
    {
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Split-mode hosts disable trimming and retain engine APIs for customer assemblies.")]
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

    /// <summary>Loads customer assemblies from memory into a collectible context and instantiates <paramref name="entry"/>.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Split-mode hosts disable trimming and retain engine APIs for customer assemblies.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Customer entry types are preserved inside unstripped split assemblies.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Split-mode loader is invoked only by CoreCLR R2R hosts, never NativeAOT single binaries.")]
    public static LoadedSplitGame Load(
        IReadOnlyDictionary<string, byte[]> assemblies,
        ContentGameEntry entry)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        ArgumentNullException.ThrowIfNull(entry);

        if (!AssetManifest.IsSafeAssemblyName(entry.Assembly))
            throw new InvalidDataException($"Invalid split game entry assembly \"{entry.Assembly}\".");
        if (!assemblies.ContainsKey(entry.Assembly))
            throw new InvalidDataException($"Split bundle is missing entry assembly \"{entry.Assembly}\".");

        var bySimpleName = new Dictionary<string, byte[]>(assemblies.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (fileName, bytes) in assemblies)
        {
            if (!AssetManifest.IsSafeAssemblyName(fileName))
                throw new InvalidDataException($"Invalid split assembly name \"{fileName}\".");
            var simple = Path.GetFileNameWithoutExtension(fileName);
            if (!bySimpleName.TryAdd(simple, bytes))
                throw new InvalidDataException($"Duplicate split assembly simple name \"{simple}\".");
        }

        var alc = new MemorySplitLoadContext(bySimpleName, $"icicle-split-{Path.GetFileNameWithoutExtension(entry.Assembly)}");
        try
        {
            var entrySimple = Path.GetFileNameWithoutExtension(entry.Assembly);
            var entryAsm = alc.LoadFromAssemblyName(new AssemblyName(entrySimple));
            return new LoadedSplitGame(() => InstantiateEntry(entryAsm, entry.Type, entry.Member), alc, entry.Assembly);
        }
        catch
        {
            alc.Unload();
            throw;
        }
    }

    private static bool IsSameAssemblyAccessible(MethodBase method) =>
        method.IsPublic || method.IsAssembly || method.IsFamilyOrAssembly;

    private static bool IsSameAssemblyAccessible(FieldInfo field) =>
        field.IsPublic || field.IsAssembly || field.IsFamilyOrAssembly;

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

    /// <summary>Creates the <see cref="IPlugin"/> of the entry <paramref name="member"/> of the type named <paramref name="typeName"/>.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Entry type resides in an unstripped customer assembly.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Entry type resides in an unstripped customer assembly.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Entry type resides in an unstripped customer assembly.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "Entry type constructor is invoked only on dynamically loaded Games.")]
    internal static IPlugin InstantiateEntry(Assembly assembly, string typeName, string member)
    {
        var type = assembly.GetType(typeName, throwOnError: false, ignoreCase: false)
            ?? throw new InvalidDataException($"Entry type \"{typeName}\" was not found in \"{assembly.GetName().Name}\".");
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
        else if (type.GetField(member, AnyAccess | BindingFlags.Static) is { } field &&
                 IsSameAssemblyAccessible(field))
        {
            instance = field.GetValue(null);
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
