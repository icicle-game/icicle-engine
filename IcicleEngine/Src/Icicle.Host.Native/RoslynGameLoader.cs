using System.Text;
using Icicle.Core;
#if ICICLE_ROSLYN
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Icicle.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
#endif

namespace Icicle.Host.Native;

/// <summary>
/// The member that creates a Game's <see cref="IPlugin"/>: its CLR type name (with <c>+</c> for nested types), the member name
/// (<c>CreatePlugin</c>, <c>Default</c> or <c>.ctor</c>), and the C# expression a published build calls it by.
/// </summary>
public sealed record GameEntry(string Type, string Member, string Expression)
{
    /// <summary>The engine assemblies and namespaces that the code of the Game and its libraries uses, each with the engine assemblies that bring it.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> EngineUse { get; init; } = new Dictionary<string, IReadOnlySet<string>>();
}

/// <summary>One loaded revision of a Game <see cref="IPlugin"/> with its unload hook.</summary>
public sealed class LoadedGameRevision : IDisposable
{
    private Action? _unload;

    public LoadedGameRevision(
        IPlugin plugin,
        int revision,
        Action? unload = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        Plugin = plugin;
        Revision = revision;
        _unload = unload;
    }

    public IPlugin Plugin { get; }
    public int Revision { get; }
    public IReadOnlyList<string> GeneratorWarnings { get; init; } = [];

    internal void LogWarnings(App app)
    {
        foreach (var message in GeneratorWarnings) app.Log.Write(LogLevel.Warn, "compiler", message);
    }

    public void Unload() => Interlocked.Exchange(ref _unload, null)?.Invoke();

    public void Dispose() => Unload();
}

/// <summary>Opens Projects and loads Game plugins from static bindings or dynamic C# sources.</summary>
public static class GameLoader
{
    /// <summary>Opens the Project at <paramref name="dir"/>, or returns <see langword="null"/> when <paramref name="dir"/> is not a directory.</summary>
    public static async Task<OpenedProject?> OpenProjectAsync(
        string dir,
        bool baked = true,
        CancellationToken cancellationToken = default)
    {
        var opened = await OpenProjectWithPacksAsync(dir, baked, cancellationToken).ConfigureAwait(false);
        if (opened is null)
            return null;
        opened.Value.PackSet?.Dispose();
        return opened.Value.Project;
    }

    internal static async Task<(OpenedProject Project, ContentPackSet? PackSet)?> OpenProjectWithPacksAsync(
        string dir,
        bool baked = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return null;

        var root = Path.GetFullPath(dir);
        var contentDir = Path.Combine(root, AssetManifest.ContentDirName);
        ContentPackSet? packSet = null;
        Task<AssetManifest?> ReadPackedManifestAsync()
        {
            if (!baked || !ContentPackStore.HasPacks(contentDir))
                return Task.FromResult<AssetManifest?>(null);
            packSet = ContentPackSet.OpenDirectory(contentDir);
            return Task.FromResult<AssetManifest?>(packSet.MergedManifest);
        }
        Task<string> ReadAsync(string relative) => ReadProjectTextAsync(root, relative, cancellationToken);
        Task<IEnumerable<(string Path, string Id)>> IdsAsync(IReadOnlyList<string> dirs, IReadOnlyList<string> authored)
        {
            var scanner = new AssetIdScanner(root, dirs);
            return Task.FromResult<IEnumerable<(string Path, string Id)>>(scanner.Scan(authored));
        }

        try
        {
            var project = await ProjectManifestCodec.OpenProjectAsync(root, ReadAsync, baked, IdsAsync, ReadPackedManifestAsync).ConfigureAwait(false);
            return (project, packSet);
        }
        catch
        {
            packSet?.Dispose();
            throw;
        }
    }

    /// <summary>Resolves a source Scene path (absolute or Project-relative) under the Project root.</summary>
    public static string SceneFileOf(OpenedProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Path.GetFullPath(path, project.Root);
    }

    /// <summary>Compiles <paramref name="source"/> and creates its Game <see cref="IPlugin"/>.</summary>
    public static LoadedGameRevision LoadFromSource(
        GameSource source,
        int revision = 1,
        CodeRevisionTracker? tracker = null)
    {
#if ICICLE_ROSLYN
        return RoslynGameLoader.Load(source, revision, tracker);
#else
        throw new IcicleError(
            IcicleErrorCodes.BadState,
            "Dynamic C# compilation is unavailable in ahead-of-time published builds.",
            hint: "Pass the compiled Game as an IPlugin.");
#endif
    }

    private static async Task<string> ReadProjectTextAsync(string root, string relative, CancellationToken ct)
    {
        var full = Path.Combine(root, relative);
        try
        {
            return await File.ReadAllTextAsync(full, Encoding.UTF8, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new NotFoundError($"No file \"{relative}\".", ex);
        }
    }
}

#if ICICLE_ROSLYN
/// <summary>
/// Decides how a Game's <c>.cs</c> files compile and which member is its entry. <see cref="Load"/> compiles them in memory
/// into a collectible <see cref="AssemblyLoadContext"/>, so each <see cref="NativeAppHost.RebuildAsync"/> can hot-reload and
/// unload earlier revisions; <see cref="FindEntry"/> answers the same entry for a published build.
/// </summary>
public static class RoslynGameLoader
{
    private const int MaxCachedTrees = 2048;

    private static readonly CSharpParseOptions ParseOptions =
        new(LanguageVersion.Latest, DocumentationMode.None, SourceCodeKind.Regular);

    private static readonly SyntaxTree ImplicitUsings = CSharpSyntaxTree.ParseText(
        string.Concat(GameCompileSettings.ImplicitUsings.Select(static ns => $"global using {ns};\n")), ParseOptions);

    private static readonly StringComparer PathComparer =
        PathCase.Comparer;

    private static ImmutableArray<ISourceGenerator> CreateGenerators(bool sameOnEveryMachine) =>
        [new IcicleComponentGenerator().AsSourceGenerator(),
         new UnequalMathGenerator(sameOnEveryMachine).AsSourceGenerator(),
         new System.Text.Json.SourceGeneration.JsonSourceGenerator().AsSourceGenerator()];

    private readonly record struct CachedReference(long Length, long LastWriteTicks, PortableExecutableReference Reference);
    private readonly record struct CachedSyntaxTree(long Length, long LastWriteTicks, SyntaxTree Tree);

    private static readonly ConcurrentDictionary<string, CachedReference> s_refCache = new(PathComparer);
    private static readonly ConcurrentDictionary<string, CachedSyntaxTree> s_treeCache = new(PathComparer);

    /// <summary>Returns a cached parsed <see cref="SyntaxTree"/> for <paramref name="filePath"/> keyed by file length and last-write timestamp.</summary>
    private static SyntaxTree GetOrParseSyntaxTree(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        var info = new FileInfo(full);
        var len = info.Length;
        var ticks = info.LastWriteTimeUtc.Ticks;
        if (s_treeCache.TryGetValue(full, out var cached) && cached.Length == len && cached.LastWriteTicks == ticks)
            return cached.Tree;

        var text = File.ReadAllText(full, Encoding.UTF8);
        var tree = CSharpSyntaxTree.ParseText(text, ParseOptions, path: full, encoding: Encoding.UTF8);
        if (s_treeCache.Count >= MaxCachedTrees)
            s_treeCache.Clear();
        s_treeCache[full] = new CachedSyntaxTree(len, ticks, tree);
        return tree;
    }

    /// <summary>
    /// Finds the entry of the Game: an accessible static <c>CreatePlugin()</c>, else a static <c>Default</c>, else a class with
    /// a parameterless constructor, each of a type that implements <see cref="IPlugin"/>. A type named after the entry script
    /// (<c>Game</c> or <c>GamePlugin</c> for <c>Game.cs</c>) goes before all others.
    /// </summary>
    public static GameEntry FindEntry(GameSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var assemblies = Compile(source, "IcicleGame");
        return FindEntry(assemblies[^1], source) with { EngineUse = EngineUseOf(assemblies) };
    }

    /// <summary>What the compiled code refers to, and what the namespaces it opens come from: these too must be there for it to compile.</summary>
    private static Dictionary<string, IReadOnlySet<string>> EngineUseOf(List<Compilation> assemblies)
    {
        static bool IsEngine(string assembly) => assembly.StartsWith("Icicle.", StringComparison.Ordinal);
        var use = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var engine = assemblies[^1].References.Select(assemblies[^1].GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>().Where(static a => IsEngine(a.Name)).ToDictionary(
            static assembly => assembly.Name,
            static assembly => assembly.Modules.SelectMany(static module => module.ReferencedAssemblies).Select(static used => used.Name).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        void Uses(string name, IEnumerable<string> definedBy)
        {
            var by = definedBy.ToHashSet(StringComparer.Ordinal);
            while (engine.Where(assembly => assembly.Value.Overlaps(by)).Select(static assembly => assembly.Key).ToArray().Count(by.Add) > 0) { }
            use.TryAdd(name, by);
        }

        foreach (var compilation in assemblies)
        {
            using var image = new MemoryStream();
            // Whoever builds it reports the errors.
            if (!compilation.Emit(image).Success) continue;
            image.Position = 0;
            using var pe = new PEReader(image);
            var metadata = pe.GetMetadataReader();
            foreach (var reference in metadata.AssemblyReferences)
            {
                var name = metadata.GetString(metadata.GetAssemblyReference(reference).Name);
                if (IsEngine(name)) Uses(name, [name]);
            }
            foreach (var tree in compilation.SyntaxTrees)
            {
                foreach (var opened in tree.GetRoot().DescendantNodes(static node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>())
                {
                    if (opened.NamespaceOrType is not { } name || compilation.GetSemanticModel(tree).GetSymbolInfo(name).Symbol is not INamespaceSymbol space) continue;
                    var definedBy = space.ConstituentNamespaces.Select(static part => part.ContainingAssembly.Name).ToArray();
                    if (definedBy.All(IsEngine)) Uses(space.ToDisplayString(), definedBy);
                }
            }
        }
        return use;
    }

    private static GameEntry FindEntry(Compilation compilation, GameSource source)
    {
        var pluginType = compilation.GetTypeByMetadataName(typeof(IPlugin).FullName!)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Cannot find Icicle.Core.dll in \"{AppContext.BaseDirectory}\".");
        bool IsPlugin(ITypeSymbol type) =>
            SymbolEqualityComparer.Default.Equals(type, pluginType) || type.AllInterfaces.Contains(pluginType, SymbolEqualityComparer.Default);
        bool IsAccessible(ISymbol symbol) => compilation.IsSymbolAccessibleWithin(symbol, compilation.Assembly);

        var stem = Path.GetFileNameWithoutExtension(source.EntryScript);
        var candidates = new List<(int Priority, GameEntry Entry)>();
        foreach (var type in TypesIn(compilation.Assembly.GlobalNamespace))
        {
            if (type.IsGenericType || !IsAccessible(type)) continue;
            var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            int rank;
            GameEntry entry;
            if (type.GetMembers("CreatePlugin").Any(m => m is IMethodSymbol { IsStatic: true, IsGenericMethod: false, Parameters.Length: 0 } method &&
                    IsAccessible(method) && IsPlugin(method.ReturnType)))
            {
                (rank, entry) = (0, new GameEntry(ReflectionName(type), "CreatePlugin", $"{name}.CreatePlugin()"));
            }
            else if (type.GetMembers("Default").Any(m => m.IsStatic && m switch
                {
                    IPropertySymbol { GetMethod: { } getter } property => IsAccessible(getter) && IsPlugin(property.Type),
                    IFieldSymbol field => IsAccessible(field) && IsPlugin(field.Type),
                    _ => false,
                }))
            {
                (rank, entry) = (1, new GameEntry(ReflectionName(type), "Default", $"{name}.Default"));
            }
            else if (type is { TypeKind: TypeKind.Class, IsAbstract: false } && IsPlugin(type) &&
                type.InstanceConstructors.Any(c => c.Parameters.IsEmpty && IsAccessible(c)))
            {
                (rank, entry) = (2, new GameEntry(ReflectionName(type), ".ctor", $"new {name}()"));
            }
            else
            {
                continue;
            }
            var named = string.Equals(type.Name, stem, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type.Name, $"{stem}Plugin", StringComparison.OrdinalIgnoreCase);
            candidates.Add((named ? rank : rank + 10, entry));
        }

        if (candidates.Count == 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot find the entry of the Game \"{source.EntryScript}\": no accessible type implements IPlugin or has a static CreatePlugin() or Default that returns one.",
                hint: "Export `public static IPlugin CreatePlugin()`, `public static IPlugin Default`, or a public class implementing IPlugin with a parameterless constructor.");
        }
        var first = candidates.Min(static c => c.Priority);
        var best = candidates.Where(c => c.Priority == first).Select(static c => c.Entry).ToArray();
        if (best.Length > 1)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot choose the entry of the Game \"{source.EntryScript}\" between {string.Join(" and ", best.Select(static e => e.Expression).Order(StringComparer.Ordinal))}.",
                hint: $"Name the entry type {stem} after the script, or give it a static CreatePlugin().");
        }
        return best[0];
    }

    private static IEnumerable<INamedTypeSymbol> TypesIn(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is not INamespaceOrTypeSymbol inner || inner is INamedTypeSymbol { IsFileLocal: true }) continue;
            if (inner is INamedTypeSymbol type) yield return type;
            foreach (var nested in TypesIn(inner)) yield return nested;
        }
    }

    private static string ReflectionName(INamedTypeSymbol type) =>
        type.ContainingType is { } outer ? $"{ReflectionName(outer)}+{type.MetadataName}"
        : type.ContainingNamespace.IsGlobalNamespace ? type.MetadataName
        : $"{NamespaceName(type.ContainingNamespace)}.{type.MetadataName}";

    private static string NamespaceName(INamespaceSymbol ns) =>
        ns.ContainingNamespace.IsGlobalNamespace ? ns.MetadataName : $"{NamespaceName(ns.ContainingNamespace)}.{ns.MetadataName}";

    /// <summary>The compiled libraries of a Game, each after the ones it uses, then the Game itself.</summary>
    internal static List<Compilation> Compile(GameSource source, string gameName, List<string>? warnings = null)
    {
        if (!File.Exists(source.EntryScript))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot load the Game \"{source.EntryScript}\": file does not exist.");
        }
        var engine = CollectMetadataReferences();
        var assemblies = new List<Compilation>();
        var compiled = new Dictionary<string, MetadataReference>();
        var libraries = source.CollectLibraries();
        foreach (var library in libraries)
        {
            Add(library.Name, GameSource.FilesUnder(library.Directory), library.Uses, library.ImplicitUsings, library.AllowUnsafe);
            compiled[library.ProjectFile] = assemblies[^1].ToMetadataReference();
        }
        Add(gameName, source.CollectFiles(), libraries, implicitUsings: true, allowUnsafe: true);
        return assemblies;

        void Add(string name, IReadOnlyList<string> files, IReadOnlyList<LibraryProject> uses, bool implicitUsings, bool allowUnsafe)
        {
            var parsed = CSharpCompilation.Create(
                name,
                [.. implicitUsings ? [ImplicitUsings] : Array.Empty<SyntaxTree>(), .. files.Select(GetOrParseSyntaxTree)],
                [.. engine, .. uses.Select(used => compiled[used.ProjectFile])],
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Debug,
                    allowUnsafe: allowUnsafe,
                    nullableContextOptions: NullableContextOptions.Enable));
            var driver = CreateGeneratorDriver(source.IsPlayedTogether).RunGeneratorsAndUpdateCompilation(parsed, out var compilation, out var diagnostics);
            if (diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error)
                || driver.GetRunResult().Results.Any(static result => result.Exception is not null))
            {
                throw CompileFailure(source, diagnostics.Select(static d => d.ToString()));
            }
            warnings?.AddRange(diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Warning).Select(static d => d.ToString()));
            assemblies.Add(compilation);
        }
    }

    private static GeneratorDriver CreateGeneratorDriver(bool sameOnEveryMachine)
    {
        try
        {
            return CSharpGeneratorDriver.Create(CreateGenerators(sameOnEveryMachine), parseOptions: ParseOptions);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException)
        {
            throw new IcicleError(IcicleErrorCodes.BadState,
                $"Cannot load source generators from '{AppContext.BaseDirectory}'. Expected Icicle.Generators.dll and System.Text.Json.SourceGeneration.dll. {ex.Message}",
                innerException: ex);
        }
    }

    private static IcicleError CompileFailure(GameSource source, IEnumerable<string> errors) => new(
        IcicleErrorCodes.InvalidInput,
        $"Cannot compile the Game \"{source.EntryScript}\":\n{string.Join('\n', errors)}");

    /// <summary>Compiles <paramref name="source"/> and creates its Game <see cref="IPlugin"/>.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    public static LoadedGameRevision Load(
        GameSource source,
        int revision = 1,
        CodeRevisionTracker? tracker = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        tracker?.Record(revision, source);
        var warnings = new List<string>();
        var assemblies = Compile(source, $"IcicleGame_Rev{revision}_{Guid.NewGuid():N}", warnings);

        var alc = new CollectibleGameLoadContext(revision);
        try
        {
            Assembly? game = null;
            foreach (var compilation in assemblies)
            {
                using var peStream = new MemoryStream();
                using var pdbStream = new MemoryStream();
                var emit = compilation.Emit(peStream, pdbStream);
                if (!emit.Success)
                {
                    throw CompileFailure(source, warnings.Concat(emit.Diagnostics
                        .Where(static d => d.Severity == DiagnosticSeverity.Error)
                        .Select(static d => d.ToString())));
                }
                peStream.Position = 0;
                pdbStream.Position = 0;
                game = alc.LoadFromStream(peStream, pdbStream);
            }
            return new LoadedGameRevision(CreatePlugin(game!, FindEntry(assemblies[^1], source), source), revision, alc.Unload)
            {
                GeneratorWarnings = warnings,
            };
        }
        catch
        {
            alc.Unload();
            throw;
        }
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    private static List<MetadataReference> CollectMetadataReferences()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<MetadataReference>();

        void AddPath(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return;
            var fileName = Path.GetFileName(path);
            if (string.Equals(fileName, "Icicle.Generators.dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "System.Text.Json.SourceGeneration.dll", StringComparison.OrdinalIgnoreCase))
                return;
            if (!seen.Add(fileName))
                return;
            var full = Path.GetFullPath(path);
            var info = new FileInfo(full);
            if (!info.Exists)
            {
                seen.Remove(fileName);
                return;
            }
            var len = info.Length;
            var ticks = info.LastWriteTimeUtc.Ticks;
            if (s_refCache.TryGetValue(full, out var cached) && cached.Length == len && cached.LastWriteTicks == ticks)
            {
                refs.Add(cached.Reference);
                return;
            }
            var created = MetadataReference.CreateFromFile(full);
            s_refCache[full] = new CachedReference(len, ticks, created);
            refs.Add(created);
        }

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic) continue;
            var name = asm.GetName().Name;
            if (name is not null && name.StartsWith("IcicleGame_Rev", StringComparison.Ordinal))
                continue;
            try
            {
                AddPath(asm.Location);
            }
            catch
            {
                // Ignore assemblies without a backing file path.
            }
        }

        void AddEngineDirectory(string? dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return;
            foreach (var dll in Directory.EnumerateFiles(dir, "Icicle.*.dll"))
            {
                var name = Path.GetFileName(dll);
                if (name.EndsWith(".Tests.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                AddPath(dll);
            }
        }

        AddEngineDirectory(AppContext.BaseDirectory);
        AddEngineDirectory(LoaderDirectory());

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                AddPath(path);
        }

        return refs;
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    private static string? LoaderDirectory()
    {
        try
        {
            var loc = typeof(RoslynGameLoader).Assembly.Location;
            return string.IsNullOrEmpty(loc) ? null : Path.GetDirectoryName(loc);
        }
        catch
        {
            return null;
        }
    }

    private static IPlugin CreatePlugin(Assembly assembly, GameEntry entry, GameSource source)
    {
        try
        {
            return SplitGameLoader.InstantiateEntry(assembly, entry.Type, entry.Member);
        }
        catch (Exception ex) when (ex is not IcicleError)
        {
            var cause = ex;
            while (cause is TargetInvocationException or TypeInitializationException && cause.InnerException is { } inner) cause = inner;
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot load the Game \"{source.EntryScript}\": {cause.Message}",
                innerException: cause);
        }
    }

    private sealed class CollectibleGameLoadContext(int revision)
        : AssemblyLoadContext($"icicle-game-rev-{revision}", isCollectible: true)
    {
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var simple = assemblyName.Name;
            if (string.IsNullOrEmpty(simple) ||
                !simple.StartsWith("Icicle.", StringComparison.Ordinal) ||
                simple.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            foreach (var loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, simple, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }

            var candidateFile = $"{simple}.dll";
            foreach (var dir in new[] { AppContext.BaseDirectory, LoaderDirectory() })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                var full = Path.Combine(dir, candidateFile);
                if (File.Exists(full))
                    return Default.LoadFromAssemblyPath(full);
            }

            return null;
        }
    }
}
#endif
