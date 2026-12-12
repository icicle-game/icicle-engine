using System.Text;
using Icicle.Core;
using Icicle.IO;
#if ICICLE_ROSLYN
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;
using Icicle.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
#endif

namespace Icicle.Host.Native;

/// <summary>One loaded revision of a Game <see cref="IPlugin"/> with its tracked source files and unload hook.</summary>
public sealed class LoadedGameRevision : IDisposable
{
    private Action? _unload;

    public LoadedGameRevision(
        IPlugin plugin,
        int revision,
        IReadOnlyDictionary<string, string>? files = null,
        Action? unload = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        Plugin = plugin;
        Revision = revision;
        Files = files ?? EmptyFiles;
        _unload = unload;
    }

    public IPlugin Plugin { get; }
    public int Revision { get; }
    public IReadOnlyDictionary<string, string> Files { get; }
    public IReadOnlyList<string> GeneratorWarnings { get; init; } = [];

    internal void LogWarnings(App app)
    {
        foreach (var message in GeneratorWarnings) app.Log.Write(LogLevel.Warn, "compiler", message);
    }

    public void Unload() => Interlocked.Exchange(ref _unload, null)?.Invoke();

    public void Dispose() => Unload();

    private static readonly IReadOnlyDictionary<string, string> EmptyFiles =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>A Project opened with a statically linked <see cref="IPlugin"/> (works under AOT compilation).</summary>
public sealed record BundledProject(
    OpenedProject Project,
    IPlugin Game,
    IReadOnlyList<AssetMount> Mounts,
    string? StartSceneFile);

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

    /// <summary>
    /// Opens the Project at <paramref name="dir"/> bound directly to a statically compiled <paramref name="game"/>
    /// plugin without dynamic source compilation (supported under <c>PublishAot=true</c>).
    /// </summary>
    public static async Task<BundledProject> OpenBundledProjectAsync(
        string dir,
        IPlugin game,
        bool baked = true,
        string? assetsOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        var project = await OpenProjectAsync(dir, baked: baked && assetsOverride is null, cancellationToken).ConfigureAwait(false)
            ?? throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"\"{dir}\" is not a Project directory.",
                hint: ProjectManifestCodec.NoProjectManifestHint);

        var mounts = project.Baked
            ? AssetMounts.ContentMounts(project.Root, project.Manifest)
            : AssetMounts.ProjectMounts(project.Root, project.Manifest, assetsOverride is null ? null : Path.GetFullPath(assetsOverride));
        var startScene = await project.GetStartScenePathAsync().ConfigureAwait(false);
        var startSceneFile = startScene is null
            ? null
            : (project.Baked ? startScene : SceneFileOf(project, startScene));
        return new BundledProject(project, game, mounts, startSceneFile);
    }

    /// <summary>Loads a Game <see cref="IPlugin"/> from a C# source directory or single <c>.cs</c> file.</summary>
    public static LoadedGameRevision LoadFromSource(
        string codeRootOrFile,
        string? entryScriptPath = null,
        int revision = 1,
        CodeRevisionTracker? tracker = null)
    {
#if ICICLE_ROSLYN
        return RoslynGameLoader.Load(codeRootOrFile, entryScriptPath, revision, tracker);
#else
        var stamps = CollectSourceStamps(codeRootOrFile, entryScriptPath);
        tracker?.Record(revision, stamps);
        throw new IcicleError(
            IcicleErrorCodes.BadState,
            "Dynamic C# compilation is unavailable in ahead-of-time published builds.",
            hint: "Supply a compiled IPlugin via GameLoader.OpenBundledProjectAsync.");
#endif
    }

    internal static Dictionary<string, string> CollectSourceStamps(string codeRootOrFile, string? entryScriptPath)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var full = Path.GetFullPath(codeRootOrFile);
        if (File.Exists(full))
        {
            files[full] = CodeRevisionTracker.StampOf(full);
            return files;
        }
        if (Directory.Exists(full))
        {
            WalkCsFiles(full, files);
        }
        if (!string.IsNullOrEmpty(entryScriptPath))
        {
            var entryFull = Path.GetFullPath(entryScriptPath);
            files.TryAdd(entryFull, CodeRevisionTracker.StampOf(entryFull));
        }
        return files;
    }

    /// <summary>Collects sorted <c>.cs</c> source files under <paramref name="codeDir"/>, skipping hidden, <c>bin</c>, and <c>obj</c> directories.</summary>
    public static IReadOnlyList<string> CollectCSharpSources(string codeDir)
    {
        if (string.IsNullOrEmpty(codeDir) || !Directory.Exists(codeDir))
            return [];
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        WalkCsFiles(codeDir, files);
        var list = files.Keys.ToList();
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static void WalkCsFiles(string dir, Dictionary<string, string> files)
    {
        var entries = new DirectoryInfo(dir).GetFileSystemInfos();
        Array.Sort(entries, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        foreach (var entry in entries)
        {
            if (entry is DirectoryInfo sub)
            {
                if (!AssetId.IsPassedOver(sub.Name) &&
                    !string.Equals(sub.Name, "bin", StringComparison.Ordinal) &&
                    !string.Equals(sub.Name, "obj", StringComparison.Ordinal))
                {
                    WalkCsFiles(sub.FullName, files);
                }
            }
            else if (entry is FileInfo file && file.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                files[file.FullName] = $"{file.LastWriteTimeUtc.Ticks}:{file.Length}";
            }
        }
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
/// Compiles a Project's <c>.cs</c> files in-memory with Roslyn into a collectible
/// <see cref="AssemblyLoadContext"/> so each <see cref="NativeAppHost.RebuildAsync"/> can hot-reload
/// and unload earlier revisions.
/// </summary>
public static class RoslynGameLoader
{
    private const int MaxCachedTrees = 2048;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly CSharpParseOptions ParseOptions =
        new(LanguageVersion.Latest, DocumentationMode.None, SourceCodeKind.Regular);

    private static ImmutableArray<ISourceGenerator> CreateGenerators() =>
        [new IcicleComponentGenerator().AsSourceGenerator(),
         new System.Text.Json.SourceGeneration.JsonSourceGenerator().AsSourceGenerator()];

    private readonly record struct CachedReference(long Length, long LastWriteTicks, PortableExecutableReference Reference);
    private readonly record struct CachedSyntaxTree(long Length, long LastWriteTicks, SyntaxTree Tree);

    private static readonly ConcurrentDictionary<string, CachedReference> s_refCache = new(PathComparer);
    private static readonly ConcurrentDictionary<string, CachedSyntaxTree> s_treeCache = new(PathComparer);

    /// <summary>Returns a cached parsed <see cref="SyntaxTree"/> for <paramref name="filePath"/> keyed by file length and last-write timestamp.</summary>
    public static SyntaxTree GetOrParseSyntaxTree(string filePath)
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
    /// Discovers a zero-reflection C# expression creating the Project's Game <see cref="IPlugin"/>
    /// (<c>CreatePlugin()</c>, <c>Default</c>, or parameterless constructor) using Roslyn syntax trees
    /// so comments, string literals, and nested or block-scoped namespaces never produce false matches.
    /// </summary>
    public static string DiscoverEntryExpression(
        IReadOnlyList<string> sourceFiles,
        string? entryScriptPath = null) =>
        DiscoverEntryTarget(sourceFiles, entryScriptPath).Expr;

    /// <summary>
    /// Discovers the Game <see cref="IPlugin"/> entry point as a CLR reflection type name (with <c>+</c> for nested types),
    /// member name (<c>CreatePlugin</c>, <c>Default</c>, or <c>.ctor</c>), and static C# instantiation expression.
    /// </summary>
    public static (string ReflectionType, string Member, string Expr) DiscoverEntryTarget(
        IReadOnlyList<string> sourceFiles,
        string? entryScriptPath = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFiles);
        var stem = string.IsNullOrEmpty(entryScriptPath) ? null : Path.GetFileNameWithoutExtension(entryScriptPath);
        var candidates = new List<(int Priority, string TypeName, string ReflectionType, string Member, string Expr)>();

        foreach (var file in sourceFiles)
        {
            if (!File.Exists(file)) continue;
            var root = GetOrParseSyntaxTree(file).GetRoot();
            foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (typeDecl is InterfaceDeclarationSyntax ||
                    typeDecl.TypeParameterList is { Parameters.Count: > 0 } ||
                    !IsAccessibleFromSameAssembly(typeDecl))
                {
                    continue;
                }

                var typeName = typeDecl.Identifier.ValueText;
                var fqn = BuildGlobalTypeName(typeDecl);
                var reflectionType = BuildReflectionTypeName(typeDecl);
                var isEntryMatch = !string.IsNullOrEmpty(stem) &&
                    (string.Equals(typeName, stem, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(typeName, $"{stem}Plugin", StringComparison.OrdinalIgnoreCase));
                var basePrio = isEntryMatch ? 0 : 10;

                if (HasStaticCreatePlugin(typeDecl))
                {
                    candidates.Add((basePrio + 0, fqn, reflectionType, "CreatePlugin", $"{fqn}.CreatePlugin()"));
                    continue;
                }
                if (HasStaticDefault(typeDecl))
                {
                    candidates.Add((basePrio + 1, fqn, reflectionType, "Default", $"{fqn}.Default"));
                    continue;
                }
                if (!HasModifier(typeDecl.Modifiers, SyntaxKind.AbstractKeyword) &&
                    !HasModifier(typeDecl.Modifiers, SyntaxKind.StaticKeyword) &&
                    ImplementsIPlugin(typeDecl))
                {
                    candidates.Add((basePrio + 2, fqn, reflectionType, ".ctor", $"new {fqn}()"));
                }
            }
        }

        if (candidates.Count == 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot find a Game IPlugin entry point in \"{entryScriptPath ?? "src"}\".",
                hint: "Export `public static IPlugin CreatePlugin()`, `public static IPlugin Default`, or a public class implementing IPlugin.");
        }

        candidates.Sort(static (a, b) =>
        {
            var c = a.Priority.CompareTo(b.Priority);
            return c != 0 ? c : string.CompareOrdinal(a.TypeName, b.TypeName);
        });
        var best = candidates[0];
        return (best.ReflectionType, best.Member, best.Expr);
    }

    private static bool IsAccessibleFromSameAssembly(TypeDeclarationSyntax typeDecl)
    {
        for (SyntaxNode? cur = typeDecl; cur is not null; cur = cur.Parent)
        {
            if (cur is not TypeDeclarationSyntax td) continue;
            var mods = td.Modifiers;
            if (HasModifier(mods, SyntaxKind.FileKeyword))
                return false;
            var isNested = td.Parent is TypeDeclarationSyntax;
            if (isNested &&
                (HasModifier(mods, SyntaxKind.PrivateKeyword) ||
                 (HasModifier(mods, SyntaxKind.ProtectedKeyword) && !HasModifier(mods, SyntaxKind.InternalKeyword)) ||
                 (!HasModifier(mods, SyntaxKind.PublicKeyword) && !HasModifier(mods, SyntaxKind.InternalKeyword))))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsAccessibleMember(SyntaxTokenList mods) =>
        !HasModifier(mods, SyntaxKind.PrivateKeyword) &&
        (HasModifier(mods, SyntaxKind.PublicKeyword) || HasModifier(mods, SyntaxKind.InternalKeyword));

    private static bool HasModifier(SyntaxTokenList mods, SyntaxKind kind)
    {
        for (var i = 0; i < mods.Count; i++)
        {
            if (mods[i].IsKind(kind))
                return true;
        }
        return false;
    }

    private static string BuildGlobalTypeName(TypeDeclarationSyntax typeDecl)
    {
        var parts = new List<string>(4);
        for (SyntaxNode? cur = typeDecl; cur is not null; cur = cur.Parent)
        {
            if (cur is TypeDeclarationSyntax td)
                parts.Add(td.Identifier.ValueText);
            else if (cur is BaseNamespaceDeclarationSyntax ns)
                parts.Add(ns.Name.ToString());
        }
        parts.Reverse();
        return $"global::{string.Join('.', parts)}";
    }

    private static string BuildReflectionTypeName(TypeDeclarationSyntax typeDecl)
    {
        var types = new List<string>(2);
        var namespaces = new List<string>(2);
        for (SyntaxNode? cur = typeDecl; cur is not null; cur = cur.Parent)
        {
            if (cur is TypeDeclarationSyntax td)
                types.Add(td.Identifier.ValueText);
            else if (cur is BaseNamespaceDeclarationSyntax ns)
                namespaces.Add(ns.Name.ToString());
        }
        types.Reverse();
        namespaces.Reverse();
        var typePart = string.Join('+', types);
        return namespaces.Count == 0 ? typePart : $"{string.Join('.', namespaces)}.{typePart}";
    }

    private static bool IsPluginReturnType(TypeSyntax type) =>
        RightmostIdentifier(type) is "IPlugin" or "PluginDefinition";

    private static string? RightmostIdentifier(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        _ => null,
    };

    private static bool HasStaticCreatePlugin(TypeDeclarationSyntax typeDecl)
    {
        foreach (var member in typeDecl.Members)
        {
            if (member is MethodDeclarationSyntax m &&
                m.Identifier.ValueText == "CreatePlugin" &&
                m.ParameterList.Parameters.Count == 0 &&
                HasModifier(m.Modifiers, SyntaxKind.StaticKeyword) &&
                IsAccessibleMember(m.Modifiers) &&
                IsPluginReturnType(m.ReturnType))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasStaticDefault(TypeDeclarationSyntax typeDecl)
    {
        foreach (var member in typeDecl.Members)
        {
            if (member is PropertyDeclarationSyntax p &&
                p.Identifier.ValueText == "Default" &&
                HasModifier(p.Modifiers, SyntaxKind.StaticKeyword) &&
                IsAccessibleMember(p.Modifiers) &&
                IsPluginReturnType(p.Type))
            {
                return true;
            }
            if (member is FieldDeclarationSyntax f &&
                HasModifier(f.Modifiers, SyntaxKind.StaticKeyword) &&
                IsAccessibleMember(f.Modifiers) &&
                IsPluginReturnType(f.Declaration.Type))
            {
                foreach (var v in f.Declaration.Variables)
                {
                    if (v.Identifier.ValueText == "Default")
                        return true;
                }
            }
        }
        return false;
    }

    private static bool ImplementsIPlugin(TypeDeclarationSyntax typeDecl)
    {
        if (typeDecl.BaseList is null) return false;
        foreach (var bt in typeDecl.BaseList.Types)
        {
            if (RightmostIdentifier(bt.Type) == "IPlugin")
                return true;
        }
        return false;
    }

    /// <summary>Compiles all <c>.cs</c> files under <paramref name="codeRootOrFile"/> and resolves the Game <see cref="IPlugin"/>.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    public static LoadedGameRevision Load(
        string codeRootOrFile,
        string? entryScriptPath = null,
        int revision = 1,
        CodeRevisionTracker? tracker = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeRootOrFile);
        var stamps = GameLoader.CollectSourceStamps(codeRootOrFile, entryScriptPath);
        tracker?.Record(revision, stamps);

        var sourcePaths = stamps
            .Where(static kv => kv.Value != "none")
            .Select(static kv => kv.Key)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();

        if (sourcePaths.Length == 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot load the Game \"{entryScriptPath ?? codeRootOrFile}\": no .cs source files were found.");
        }

        if (!string.IsNullOrEmpty(entryScriptPath))
        {
            var entryFull = Path.GetFullPath(entryScriptPath);
            if (!File.Exists(entryFull))
            {
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"Cannot load the Game \"{entryScriptPath}\": file does not exist.");
            }
        }

        var trees = new SyntaxTree[sourcePaths.Length];
        for (var i = 0; i < sourcePaths.Length; i++)
            trees[i] = GetOrParseSyntaxTree(sourcePaths[i]);

        Compilation compilation = CSharpCompilation.Create(
            $"IcicleGame_Rev{revision}_{Guid.NewGuid():N}",
            trees,
            CollectMetadataReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug,
                nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver;
        try
        {
            driver = CSharpGeneratorDriver.Create(CreateGenerators(), parseOptions: ParseOptions);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException)
        {
            throw new IcicleError(IcicleErrorCodes.BadState,
                $"Cannot load source generators from '{AppContext.BaseDirectory}'. Expected Icicle.Generators.dll and System.Text.Json.SourceGeneration.dll. {ex.Message}",
                innerException: ex);
        }
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out compilation, out var generatorDiagnostics);
        if (generatorDiagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error)
            || driver.GetRunResult().Results.Any(static result => result.Exception is not null))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot compile the Game \"{entryScriptPath ?? codeRootOrFile}\":\n{string.Join('\n', generatorDiagnostics)}");
        }

        using var peStream = new MemoryStream();
        using var pdbStream = new MemoryStream();
        var emit = compilation.Emit(peStream, pdbStream);
        if (!emit.Success)
        {
            var errors = generatorDiagnostics.Where(static d => d.Severity == DiagnosticSeverity.Warning)
                .Concat(emit.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error))
                .Select(static d => d.ToString())
                .ToArray();
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot compile the Game \"{entryScriptPath ?? codeRootOrFile}\":\n{string.Join('\n', errors)}");
        }

        peStream.Position = 0;
        pdbStream.Position = 0;

        var alc = new CollectibleGameLoadContext(revision);
        try
        {
            var assembly = alc.LoadFromStream(peStream, pdbStream);
            var stem = !string.IsNullOrEmpty(entryScriptPath)
                ? Path.GetFileNameWithoutExtension(entryScriptPath)
                : (File.Exists(codeRootOrFile) ? Path.GetFileNameWithoutExtension(codeRootOrFile) : null);
            var plugin = DiscoverPlugin(assembly, stem, entryScriptPath ?? codeRootOrFile);
            return new LoadedGameRevision(plugin, revision, stamps, alc.Unload)
            {
                GeneratorWarnings = generatorDiagnostics.Where(static d => d.Severity == DiagnosticSeverity.Warning)
                    .Select(static d => d.ToString()).ToArray(),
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

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Roslyn dynamic compilation runs only when PublishAot is disabled.")]
    private static IPlugin DiscoverPlugin(Assembly assembly, string? entryStem, string label)
    {
        var candidates = new List<(Type Type, int Priority, Func<IPlugin> Create)>();
        const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        foreach (var type in assembly.GetTypes())
        {
            if (type.IsGenericTypeDefinition || !SplitGameLoader.IsSameAssemblyAccessibleType(type))
                continue;

            var nameMatch = !string.IsNullOrEmpty(entryStem) &&
                (string.Equals(type.Name, entryStem, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(type.Name, $"{entryStem}Plugin", StringComparison.OrdinalIgnoreCase));
            var basePrio = nameMatch ? 0 : 10;

            var createMethod = type.GetMethod("CreatePlugin", staticFlags, binder: null, Type.EmptyTypes, null);
            if (createMethod is not null &&
                SplitGameLoader.IsSameAssemblyAccessible(createMethod) &&
                typeof(IPlugin).IsAssignableFrom(createMethod.ReturnType))
            {
                candidates.Add((type, basePrio + 0, () =>
                    (IPlugin)(createMethod.Invoke(null, null)
                        ?? throw new InvalidOperationException($"{type.FullName}.CreatePlugin() returned null."))));
                continue;
            }

            var defaultProp = type.GetProperty("Default", staticFlags);
            if (defaultProp is { GetMethod: { } getter } &&
                SplitGameLoader.IsSameAssemblyAccessible(getter) &&
                getter.GetParameters().Length == 0 &&
                typeof(IPlugin).IsAssignableFrom(defaultProp.PropertyType))
            {
                candidates.Add((type, basePrio + 1, () =>
                    (IPlugin)(defaultProp.GetValue(null)
                        ?? throw new InvalidOperationException($"{type.FullName}.Default was null."))));
                continue;
            }

            var defaultField = type.GetField("Default", staticFlags);
            if (defaultField is not null &&
                SplitGameLoader.IsSameAssemblyAccessible(defaultField) &&
                typeof(IPlugin).IsAssignableFrom(defaultField.FieldType))
            {
                candidates.Add((type, basePrio + 1, () =>
                    (IPlugin)(defaultField.GetValue(null)
                        ?? throw new InvalidOperationException($"{type.FullName}.Default was null."))));
                continue;
            }

            if (!type.IsAbstract && !type.IsInterface && typeof(IPlugin).IsAssignableFrom(type))
            {
                var ctor = type.GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    binder: null,
                    Type.EmptyTypes,
                    null);
                if (ctor is not null && SplitGameLoader.IsSameAssemblyAccessible(ctor))
                {
                    candidates.Add((type, basePrio + 2, () => (IPlugin)ctor.Invoke(null)));
                }
            }
        }

        if (candidates.Count == 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot load the Game \"{label}\": no type implements IPlugin or exports static CreatePlugin() / Default.");
        }

        candidates.Sort(static (a, b) =>
        {
            var cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Type.FullName, b.Type.FullName);
        });

        try
        {
            return candidates[0].Create();
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot load the Game \"{label}\": {ex.InnerException.Message}",
                innerException: ex.InnerException);
        }
        catch (Exception ex) when (ex is not IcicleError)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"Cannot load the Game \"{label}\": {ex.Message}",
                innerException: ex);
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
