using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Icicle.Gpu;

namespace Icicle.Render.Shaders;

/// <summary>Importable WESL shader modules keyed by library-relative path (for example, <c>./lighting.wesl</c>).</summary>
public sealed record ShaderLibrary
{
    public required string Name { get; init; }
    public string Edition { get; init; } = "2026_pre";
    public required IReadOnlyDictionary<string, string> Modules { get; init; }
    internal bool Trusted { get; init; }

    public ShaderLibrary() { }

    [SetsRequiredMembers]
    public ShaderLibrary(
        string name,
        IReadOnlyDictionary<string, string> modules,
        string edition = "2026_pre")
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(edition);
        Name = name;
        Modules = modules;
        Edition = edition;
    }

    private static readonly ConcurrentDictionary<string, ShaderLibrary> Interned = new(StringComparer.Ordinal);

    internal static ShaderLibrary GetOrAdd(string name, IReadOnlyDictionary<string, string> modules, bool trusted = false)
    {
        var keys = new string[modules.Count];
        var i = 0;
        foreach (var k in modules.Keys) keys[i++] = k;
        Array.Sort(keys, StringComparer.Ordinal);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Encoding.UTF8.GetBytes(name));
        for (var j = 0; j < keys.Length; j++)
        {
            hasher.AppendData("\0"u8);
            hasher.AppendData(Encoding.UTF8.GetBytes(keys[j]));
            hasher.AppendData("\0"u8);
            hasher.AppendData(Encoding.UTF8.GetBytes(modules[keys[j]]));
        }
        Span<byte> digest = stackalloc byte[32];
        hasher.GetHashAndReset(digest);
        var cacheKey = $"{(trusted ? 'T' : 'U')}:{name}:{Convert.ToHexStringLower(digest)}";
        return Interned.GetOrAdd(cacheKey, _ => new ShaderLibrary(name, modules) { Trusted = trusted });
    }
}

/// <summary>Inputs for linking one WESL shader variant into WGSL.</summary>
public sealed record LinkShaderOptions
{
    public required IEnumerable<ShaderLibrary> Libraries { get; init; }
    public required string Root { get; init; }
    public required CapabilityTier Tier { get; init; }
    public IEnumerable<string>? Features { get; init; }
    public IReadOnlyDictionary<string, bool>? Conditions { get; init; }
    public IReadOnlyDictionary<string, int>? Constants { get; init; }
    public IReadOnlyCollection<string>? EntryPoints { get; init; }
}

/// <summary>Registry of <see cref="ShaderLibrary"/> instances available to link a shader variant.</summary>
public sealed partial class ShaderLibraries
{
    private readonly OrderedDictionary<string, ShaderLibrary> _byName = new(StringComparer.Ordinal);

    [GeneratedRegex("^[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex LibraryNameRegex();

    /// <summary>All registered libraries in registration order.</summary>
    public IReadOnlyCollection<ShaderLibrary> All => _byName.Values;

    /// <summary>Registers a library; registering the exact same instance again is a no-op.</summary>
    public void Add(ShaderLibrary library)
    {
        ArgumentNullException.ThrowIfNull(library);
        if (_byName.TryGetValue(library.Name, out var existing) && ReferenceEquals(existing, library))
            return;

        ValidateLibraryName(library.Name);

        if (_byName.ContainsKey(library.Name))
            throw new InvalidOperationException($"Shader Library {library.Name} is already registered.");

        _byName.Add(library.Name, library);
    }

    public bool TryGet(string name, [NotNullWhen(true)] out ShaderLibrary? library)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out library);
    }

    /// <summary>Creates a shallow copy sharing the currently registered <see cref="ShaderLibrary"/> instances.</summary>
    public ShaderLibraries Clone()
    {
        var copy = new ShaderLibraries();
        foreach (var (_, lib) in _byName)
            copy._byName.Add(lib.Name, lib);
        return copy;
    }

    /// <summary>Links a shader variant against the libraries currently registered in this collection.</summary>
    public ShaderSource Link(
        string root,
        CapabilityTier tier,
        IEnumerable<string>? features = null,
        IReadOnlyDictionary<string, bool>? conditions = null,
        IReadOnlyDictionary<string, int>? constants = null,
        IReadOnlyCollection<string>? entryPoints = null) =>
        WeslLinker.Link(new LinkShaderOptions
        {
            Libraries = All,
            Root = root,
            Tier = tier,
            Features = features,
            Conditions = conditions,
            Constants = constants,
            EntryPoints = entryPoints,
        });

    internal static void ValidateLibraryName(string name)
    {
        if (!LibraryNameRegex().IsMatch(name))
        {
            throw new InvalidOperationException(
                $"Shader Library name {name} must be lowercase letters, digits and underscores.");
        }
    }
}
