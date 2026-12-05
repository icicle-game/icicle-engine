using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Icicle.Gpu;

namespace Icicle.Render.Shaders;

/// <summary>Pure C# WESL 2026_pre shader linker producing WGSL <see cref="ShaderSource"/> with source maps.</summary>
public static partial class WeslLinker
{
    private const int MaxCachedLinksPerRoot = 512;
    private static readonly ConditionalWeakTable<ShaderLibrary, LibraryCacheEntry> LibraryCache = [];
    private static long _nextLibraryId;

    [GeneratedRegex(@"^[a-z][a-z0-9]*_[A-Za-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ConditionNameRegex();

    /// <summary>Links a WESL shader variant from <paramref name="options"/> into WGSL with UTF-16 source mapping.</summary>
    public static ShaderSource Link(LinkShaderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Libraries);
        if (string.IsNullOrWhiteSpace(options.Root))
            throw new InvalidOperationException("LinkShaderOptions.Root must specify a module path.");

        var conditions = BuildConditions(options);
        var libraries = IndexLibraries(options.Libraries);
        var constants = options.Constants;
        var constantsKey = BuildConstantsKey(constants);

        var sep = options.Root.IndexOf("::", StringComparison.Ordinal);
        var rootLibName = sep < 0 ? options.Root : options.Root[..sep];
        LibraryCacheEntry? rootEntry = null;
        string? linkKey = null;
        if (libraries.TryGetValue(rootLibName, out var rootLib))
        {
            rootEntry = LibraryCache.GetValue(rootLib, static lib => new LibraryCacheEntry(lib));
            linkKey = BuildLinkKey(options.Root, libraries, conditions, constantsKey, options.EntryPoints);
            if (rootEntry.LinkResults.TryGetValue(linkKey, out var cached))
                return cached;
        }

        var session = new LinkSession(libraries, conditions, constants, constantsKey);
        var result = session.Link(options.Root, options.EntryPoints);
        if (rootEntry is not null && linkKey is not null && rootEntry.LinkResults.Count < MaxCachedLinksPerRoot)
            rootEntry.LinkResults.TryAdd(linkKey, result);
        return result;
    }

    private static string BuildLinkKey(
        string root,
        Dictionary<string, ShaderLibrary> libraries,
        Dictionary<string, bool> conditions,
        string constantsKey,
        IReadOnlyCollection<string>? entryPoints)
    {
        var sb = new StringBuilder(128);
        sb.Append(root).Append('\0');

        var libIds = new KeyValuePair<string, long>[libraries.Count];
        var li = 0;
        foreach (var (name, lib) in libraries)
        {
            var entry = LibraryCache.GetValue(lib, static l => new LibraryCacheEntry(l));
            libIds[li++] = new KeyValuePair<string, long>(name, entry.Id);
        }
        Array.Sort(libIds, static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        for (var i = 0; i < libIds.Length; i++)
            sb.Append(libIds[i].Key).Append('#').Append(libIds[i].Value.ToString(CultureInfo.InvariantCulture)).Append(';');
        sb.Append('\0');

        if (conditions.Count > 0)
        {
            var sortedConds = new KeyValuePair<string, bool>[conditions.Count];
            var ci = 0;
            foreach (var kvp in conditions)
                sortedConds[ci++] = kvp;
            Array.Sort(sortedConds, static (a, b) => string.CompareOrdinal(a.Key, b.Key));
            for (var i = 0; i < sortedConds.Length; i++)
                sb.Append(sortedConds[i].Key).Append(sortedConds[i].Value ? "=1;" : "=0;");
        }
        sb.Append('\0').Append(constantsKey).Append('\0');

        if (entryPoints is { Count: > 0 })
        {
            var sortedEps = new string[entryPoints.Count];
            var ei = 0;
            foreach (var ep in entryPoints)
                sortedEps[ei++] = ep;
            Array.Sort(sortedEps, StringComparer.Ordinal);
            string? prev = null;
            for (var i = 0; i < sortedEps.Length; i++)
            {
                if (string.Equals(sortedEps[i], prev, StringComparison.Ordinal)) continue;
                prev = sortedEps[i];
                sb.Append(prev).Append(';');
            }
        }
        return sb.ToString();
    }

    private static Dictionary<string, bool> BuildConditions(LinkShaderOptions options)
    {
        var conditions = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (options.Conditions is not null)
        {
            foreach (var (name, value) in options.Conditions)
            {
                if (name.StartsWith("icicle_tier_", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Condition {name} is set from the variant's tier, not passed directly.");
                }
                if (name.StartsWith("icicle_feature_", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Condition {name} is set from the variant's features, not passed directly.");
                }
                if (!ConditionNameRegex().IsMatch(name))
                {
                    throw new InvalidOperationException(
                        $"Condition {name} needs a namespace prefix, e.g. acme_{name}.");
                }
                conditions[name] = value;
            }
        }

        var tierKey = options.Tier switch
        {
            CapabilityTier.T0 => "icicle_tier_t0",
            CapabilityTier.T1 => "icicle_tier_t1",
            CapabilityTier.T2 => "icicle_tier_t2",
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.Tier, "Unsupported capability tier."),
        };
        conditions[tierKey] = true;

        if (options.Features is not null)
        {
            foreach (var feature in options.Features)
                conditions[$"icicle_feature_{feature.Replace('-', '_')}"] = true;
        }

        return conditions;
    }

    private static Dictionary<string, ShaderLibrary> IndexLibraries(IEnumerable<ShaderLibrary> libraries)
    {
        var map = new Dictionary<string, ShaderLibrary>(StringComparer.Ordinal);
        foreach (var library in libraries)
        {
            ArgumentNullException.ThrowIfNull(library);
            if (map.TryGetValue(library.Name, out var existing))
            {
                if (ReferenceEquals(existing, library))
                    continue;
                throw new InvalidOperationException($"Shader Library {library.Name} is already registered.");
            }
            ShaderLibraries.ValidateLibraryName(library.Name);
            map.Add(library.Name, library);
        }
        return map;
    }

    private static string BuildConstantsKey(IReadOnlyDictionary<string, int>? constants)
    {
        if (constants is null || constants.Count == 0)
            return string.Empty;

        var sorted = new KeyValuePair<string, int>[constants.Count];
        var idx = 0;
        foreach (var kvp in constants)
            sorted[idx++] = kvp;
        Array.Sort(sorted, static (a, b) => string.CompareOrdinal(a.Key, b.Key));

        var sb = new StringBuilder(sorted.Length * 16);
        foreach (var (k, v) in sorted)
        {
            sb.Append(k);
            sb.Append('=');
            sb.Append(v.ToString(CultureInfo.InvariantCulture));
            sb.Append(';');
        }
        return sb.ToString();
    }

    private static ParsedLibrary GetParsedLibrary(
        ShaderLibrary library,
        IReadOnlyDictionary<string, int>? constants,
        string constantsKey)
    {
        var entry = LibraryCache.GetValue(library, static lib => new LibraryCacheEntry(lib));
        var key = entry.UsesConstants ? constantsKey : string.Empty;
        return entry.ByConstants.GetOrAdd(key, _ => new ParsedLibrary(library, entry.ModuleDescriptors, entry.ConstantFreeModules, constants));
    }

    private readonly record struct ModuleDescriptor(
        string RawKey,
        string CanonicalPath,
        string[] PackageRelSegments,
        bool UsesConstants);

    private sealed class LibraryCacheEntry
    {
        public long Id { get; } = Interlocked.Increment(ref _nextLibraryId);
        public bool UsesConstants { get; }
        public Dictionary<string, ModuleDescriptor> ModuleDescriptors { get; }
        public ConcurrentDictionary<string, ParsedModule> ConstantFreeModules { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, ParsedLibrary> ByConstants { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, ShaderSource> LinkResults { get; } = new(StringComparer.Ordinal);

        public LibraryCacheEntry(ShaderLibrary library)
        {
            var uses = false;
            var descriptors = new Dictionary<string, ModuleDescriptor>(StringComparer.Ordinal);
            foreach (var (rawKey, source) in library.Modules)
            {
                var moduleUsesConstants = source.Contains("constants::", StringComparison.Ordinal);
                if (moduleUsesConstants)
                    uses = true;

                var rel = NormalizeModuleKey(rawKey);
                var segs = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var canonical = segs.Length == 0
                    ? library.Name
                    : $"{library.Name}::{string.Join("::", segs)}";
                var isRootLib = segs.Length == 1 && string.Equals(segs[0], "lib", StringComparison.Ordinal);
                var pkgRel = isRootLib ? [] : segs;
                var desc = new ModuleDescriptor(rawKey, canonical, pkgRel, moduleUsesConstants);

                descriptors[canonical] = desc;
                if (isRootLib)
                    descriptors[library.Name] = desc;
            }

            UsesConstants = uses;
            ModuleDescriptors = descriptors;
        }

        private static string NormalizeModuleKey(string key)
        {
            var s = key.Replace('\\', '/');
            while (s.StartsWith("./", StringComparison.Ordinal))
                s = s[2..];
            s = s.TrimStart('/');
            if (s.EndsWith(".wesl", StringComparison.Ordinal))
                s = s[..^5];
            else if (s.EndsWith(".wgsl", StringComparison.Ordinal))
                s = s[..^5];
            return s;
        }
    }

    private sealed class ParsedLibrary(
        ShaderLibrary library,
        Dictionary<string, ModuleDescriptor> descriptors,
        ConcurrentDictionary<string, ParsedModule> constantFreeModules,
        IReadOnlyDictionary<string, int>? constants)
    {
        private readonly ConcurrentDictionary<string, ParsedModule> _modules = new(StringComparer.Ordinal);

        public bool HasModule(string modulePath) => descriptors.ContainsKey(modulePath);

        public bool HasNamespacePrefix(string prefixWithSep)
        {
            foreach (var key in descriptors.Keys)
            {
                if (key.StartsWith(prefixWithSep, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public bool TryGetModule(string modulePath, out ParsedModule module)
        {
            if (!descriptors.TryGetValue(modulePath, out var desc))
            {
                module = null!;
                return false;
            }

            var target = desc.UsesConstants ? _modules : constantFreeModules;
            module = target.GetOrAdd(desc.CanonicalPath, _ =>
                WeslParser.Parse(
                    desc.CanonicalPath,
                    library.Name,
                    desc.PackageRelSegments,
                    library.Modules[desc.RawKey],
                    desc.UsesConstants ? constants : null));
            return true;
        }
    }

    private readonly record struct DeclKey(string ModulePath, int DeclIndex);

    private readonly record struct SymbolRef(int StartToken, int EndToken, DeclKey Target);

    private readonly record struct CharEdit(int StartChar, int EndChar, string? Replacement, int SrcStart);

    private readonly record struct SourceSegment(
        int DestStart,
        int DestEnd,
        ParsedModule Module,
        int SrcStart,
        bool IsExactCopy);

    private sealed class ActiveModule(ParsedModule parsed)
    {
        public ParsedModule Parsed { get; } = parsed;
        public List<DirectiveNode> ActiveDirectives { get; } = [];
        public Dictionary<string, string[]> ModuleAliases { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (string ModulePath, string SymbolName)> SymbolImports { get; } = new(StringComparer.Ordinal);
        public List<TopLevelDecl> ActiveDeclList { get; } = [];
        public Dictionary<string, int> ActiveDeclIndexByName { get; } = new(StringComparer.Ordinal);
        public bool ImportsResolved { get; set; }
        public List<ImportEntry> PendingImports { get; } = [];
    }

    private sealed class DeclAnalysis(ActiveModule module, TopLevelDecl decl, int declIndex)
    {
        public ActiveModule Module { get; } = module;
        public TopLevelDecl Decl { get; } = decl;
        public int DeclIndex { get; } = declIndex;
        public List<CharEdit> Edits { get; } = [];
        public List<SymbolRef> Refs { get; } = [];
    }

    private sealed class LinkSession(
        Dictionary<string, ShaderLibrary> libraries,
        Dictionary<string, bool> conditions,
        IReadOnlyDictionary<string, int>? constants,
        string constantsKey)
    {
        private readonly Dictionary<string, ParsedLibrary> _parsedLibraries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ActiveModule> _activeModules = new(StringComparer.Ordinal);
        private readonly Dictionary<DeclKey, DeclAnalysis> _analyses = [];
        private readonly Queue<DeclKey> _worklist = new();
        private readonly List<string> _moduleDiscoveryOrder = [];
        private readonly HashSet<string> _discoveredModules = new(StringComparer.Ordinal);
        private readonly HashSet<string> _allIdentifiers = new(StringComparer.Ordinal);
        private int _depth;

        private void EnterDepth(string modulePath)
        {
            if (++_depth > WeslParser.MaxRecursionDepth)
            {
                throw new InvalidOperationException(
                    $"WESL link error in '{modulePath}': maximum nesting depth ({WeslParser.MaxRecursionDepth}) exceeded.");
            }
        }
        private readonly HashSet<string> _reservedEnumerants = new(StringComparer.Ordinal);
        private readonly Dictionary<DeclKey, HashSet<string>> _shadowedByLocals = [];

        public ShaderSource Link(string rootPath, IReadOnlyCollection<string>? entryPoints)
        {
            var root = GetActiveModule(rootPath)
                ?? throw new InvalidOperationException($"Root shader module '{rootPath}' was not found.");
            EnsureImportsResolved(root);
            MarkModuleDiscovered(root.Parsed.ModulePath);

            if (entryPoints is null || entryPoints.Count == 0)
            {
                for (var i = 0; i < root.ActiveDeclList.Count; i++)
                    Enqueue(root, i);
            }
            else
            {
                foreach (var ep in entryPoints)
                {
                    if (!root.ActiveDeclIndexByName.TryGetValue(ep, out var idx))
                    {
                        throw new InvalidOperationException(
                            $"Entry point '{ep}' was not found in active module '{root.Parsed.ModulePath}'.");
                    }
                    Enqueue(root, idx);
                }
                for (var i = 0; i < root.ActiveDeclList.Count; i++)
                {
                    if (root.ActiveDeclList[i].Kind == DeclKind.ConstAssert)
                        Enqueue(root, i);
                }
            }

            while (_worklist.Count > 0)
            {
                var key = _worklist.Dequeue();
                AnalyzeDeclaration(_analyses[key]);
            }

            // Order declarations: imported modules first in discovery order, root last; source order within each module.
            var ordered = new List<DeclAnalysis>(_analyses.Count);
            foreach (var modPath in _moduleDiscoveryOrder)
            {
                if (string.Equals(modPath, root.Parsed.ModulePath, StringComparison.Ordinal))
                    continue;
                AppendModuleDecls(modPath, ordered);
            }
            AppendModuleDecls(root.Parsed.ModulePath, ordered);

            var mangledNames = AssignMangledNames(root, ordered);
            return Emit(root, ordered, mangledNames);
        }

        private void AppendModuleDecls(string modPath, List<DeclAnalysis> ordered)
        {
            var list = new List<DeclAnalysis>();
            foreach (var analysis in _analyses.Values)
            {
                if (string.Equals(analysis.Module.Parsed.ModulePath, modPath, StringComparison.Ordinal))
                    list.Add(analysis);
            }
            list.Sort(static (a, b) => a.Decl.StartToken.CompareTo(b.Decl.StartToken));
            ordered.AddRange(list);
        }

        private void MarkModuleDiscovered(string canonicalPath)
        {
            if (_discoveredModules.Add(canonicalPath))
                _moduleDiscoveryOrder.Add(canonicalPath);
        }

        private void Enqueue(ActiveModule mod, int declIndex)
        {
            var key = new DeclKey(mod.Parsed.ModulePath, declIndex);
            if (_analyses.ContainsKey(key))
                return;
            MarkModuleDiscovered(mod.Parsed.ModulePath);
            _analyses[key] = new DeclAnalysis(mod, mod.ActiveDeclList[declIndex], declIndex);
            _worklist.Enqueue(key);
        }

        private ParsedLibrary? GetLibrary(string name)
        {
            if (_parsedLibraries.TryGetValue(name, out var cached))
                return cached;
            if (!libraries.TryGetValue(name, out var lib))
                return null;
            var parsed = GetParsedLibrary(lib, constants, constantsKey);
            _parsedLibraries[name] = parsed;
            return parsed;
        }

        private bool ModuleExists(string modulePath)
        {
            var sep = modulePath.IndexOf("::", StringComparison.Ordinal);
            var libName = sep < 0 ? modulePath : modulePath[..sep];
            var lib = GetLibrary(libName);
            return lib is not null && lib.HasModule(modulePath);
        }

        private bool NamespaceExists(string[] segments)
        {
            if (segments.Length == 0)
                return false;
            var lib = GetLibrary(segments[0]);
            if (lib is null)
                return false;
            var prefix = string.Join("::", segments) + "::";
            return lib.HasNamespacePrefix(prefix);
        }

        private ActiveModule? GetActiveModule(string modulePath)
        {
            if (_activeModules.TryGetValue(modulePath, out var existing))
                return existing;

            var sep = modulePath.IndexOf("::", StringComparison.Ordinal);
            var libName = sep < 0 ? modulePath : modulePath[..sep];
            var lib = GetLibrary(libName);
            if (lib is null || !lib.TryGetModule(modulePath, out var parsed))
                return null;

            if (_activeModules.TryGetValue(parsed.ModulePath, out existing))
            {
                _activeModules[modulePath] = existing;
                return existing;
            }

            var active = new ActiveModule(parsed);
            bool? prevTaken = null;
            foreach (var item in parsed.Items)
            {
                if (!EvaluateGuard(item.Guard, ref prevTaken, parsed.ModulePath))
                    continue;

                switch (item)
                {
                    case DirectiveNode dir:
                        active.ActiveDirectives.Add(dir);
                        break;
                    case ImportNode imp:
                        active.PendingImports.AddRange(imp.Entries);
                        break;
                    case TopLevelDecl decl:
                        var idx = active.ActiveDeclList.Count;
                        active.ActiveDeclList.Add(decl);
                        if (decl.Name is not null)
                        {
                            if (!active.ActiveDeclIndexByName.TryAdd(decl.Name, idx))
                            {
                                throw new InvalidOperationException(
                                    $"Duplicate active declaration '{decl.Name}' in module '{parsed.ModulePath}'.");
                            }
                        }
                        break;
                }
            }

            _activeModules[parsed.ModulePath] = active;
            if (!string.Equals(modulePath, parsed.ModulePath, StringComparison.Ordinal))
                _activeModules[modulePath] = active;
            return active;
        }

        private void EnsureImportsResolved(ActiveModule mod)
        {
            if (mod.ImportsResolved)
                return;
            mod.ImportsResolved = true;

            foreach (var entry in mod.PendingImports)
            {
                var abs = ExpandRelativePath(mod.Parsed, entry.RawSegments);
                var fullPath = string.Join("::", abs);
                var isMod = ModuleExists(fullPath);
                var isNs = !isMod && NamespaceExists(abs);
                var boundAny = false;

                if (isMod || isNs)
                {
                    if (mod.ModuleAliases.TryGetValue(entry.LocalName, out var prevMod) &&
                        !prevMod.AsSpan().SequenceEqual(abs))
                    {
                        throw new InvalidOperationException(
                            $"Conflicting module alias '{entry.LocalName}' in module '{mod.Parsed.ModulePath}'.");
                    }
                    mod.ModuleAliases[entry.LocalName] = abs;
                    boundAny = true;
                }

                if (abs.Length >= 2)
                {
                    var parentPath = string.Join("::", abs, 0, abs.Length - 1);
                    var symbolName = abs[^1];
                    var parentMod = GetActiveModule(parentPath);
                    if (parentMod is not null)
                    {
                        if (parentMod.Parsed.AllDeclaredNames.Contains(symbolName))
                        {
                            var target = (parentMod.Parsed.ModulePath, symbolName);
                            if (mod.SymbolImports.TryGetValue(entry.LocalName, out var prevSym) &&
                                prevSym != target)
                            {
                                throw new InvalidOperationException(
                                    $"Conflicting symbol import '{entry.LocalName}' in module '{mod.Parsed.ModulePath}'.");
                            }
                            mod.SymbolImports[entry.LocalName] = target;
                            boundAny = true;
                        }
                        else if (!boundAny)
                        {
                            throw new InvalidOperationException(
                                $"Symbol '{symbolName}' does not exist in module '{parentMod.Parsed.ModulePath}' (imported by '{mod.Parsed.ModulePath}').");
                        }
                    }
                }

                if (!boundAny)
                {
                    throw new InvalidOperationException(
                        $"Cannot resolve import '{fullPath}' in module '{mod.Parsed.ModulePath}'.");
                }
            }
        }

        private static string[] ExpandRelativePath(ParsedModule from, string[] rawSegments)
        {
            if (rawSegments.Length == 0)
                return rawSegments;

            if (string.Equals(rawSegments[0], "package", StringComparison.Ordinal))
            {
                var result = new string[rawSegments.Length];
                result[0] = from.LibraryName;
                Array.Copy(rawSegments, 1, result, 1, rawSegments.Length - 1);
                return result;
            }

            if (string.Equals(rawSegments[0], "super", StringComparison.Ordinal))
            {
                var supers = 0;
                while (supers < rawSegments.Length && string.Equals(rawSegments[supers], "super", StringComparison.Ordinal))
                    supers++;

                if (supers > from.PackageRelSegments.Length)
                {
                    throw new InvalidOperationException(
                        $"Import path '{string.Join("::", rawSegments)}' in module '{from.ModulePath}' escapes package root '{from.LibraryName}'.");
                }

                var keep = from.PackageRelSegments.Length - supers;
                var tail = rawSegments.Length - supers;
                var result = new string[1 + keep + tail];
                result[0] = from.LibraryName;
                for (var i = 0; i < keep; i++)
                    result[1 + i] = from.PackageRelSegments[i];
                for (var i = 0; i < tail; i++)
                    result[1 + keep + i] = rawSegments[supers + i];
                return result;
            }

            return rawSegments;
        }

        private void AnalyzeDeclaration(DeclAnalysis analysis)
        {
            var mod = analysis.Module;
            var parsed = mod.Parsed;
            var decl = analysis.Decl;
            EnsureImportsResolved(mod);

            if (decl.Name is not null)
                _allIdentifiers.Add(decl.Name);

            AddStripAttrEdits(analysis, decl.Guard);
            var scopes = new ScopeStack();

            foreach (var r in decl.AttrExprRanges)
                ScanExprRange(analysis, r.Start, r.End, scopes);

            switch (decl.Kind)
            {
                case DeclKind.Struct:
                    AnalyzeStruct(analysis, decl, scopes);
                    break;
                case DeclKind.Function:
                    AnalyzeFunction(analysis, decl, scopes);
                    break;
                default:
                    if (decl.Kind == DeclKind.Var && decl.NameToken > decl.StartToken)
                        ReserveVarTemplateEnumerants(parsed.Tokens, decl.StartToken, decl.NameToken);
                    if (decl.BodyStartToken >= 0)
                        ScanExprRange(analysis, decl.BodyStartToken, decl.BodyEndToken, scopes);
                    break;
            }
        }

        private void AnalyzeStruct(DeclAnalysis analysis, TopLevelDecl decl, ScopeStack scopes)
        {
            var members = decl.Members!;
            var parsed = analysis.Module.Parsed;
            bool? prevTaken = null;
            StructMember? prevActive = null;

            foreach (var m in members)
            {
                if (!EvaluateGuard(m.Guard, ref prevTaken, parsed.ModulePath))
                {
                    AddSkipTokens(analysis, m.StartToken, m.EndToken, trimTrailingHorizontalSpace: false);
                    continue;
                }

                if (prevActive is not null && !prevActive.HasTrailingComma)
                {
                    var endChar = parsed.Tokens[prevActive.EndToken - 1].End;
                    analysis.Edits.Add(new CharEdit(endChar, endChar, ",", endChar));
                }
                prevActive = m;

                AddStripAttrEdits(analysis, m.Guard);
                foreach (var r in m.AttrExprRanges)
                    ScanExprRange(analysis, r.Start, r.End, scopes);
                ScanExprRange(analysis, m.TypeStartToken, m.TypeEndToken, scopes);
            }
        }

        private void AnalyzeFunction(DeclAnalysis analysis, TopLevelDecl decl, ScopeStack scopes)
        {
            var parameters = decl.Params!;
            foreach (var p in parameters)
            {
                foreach (var r in p.AttrExprRanges)
                    ScanExprRange(analysis, r.Start, r.End, scopes);
                ScanExprRange(analysis, p.TypeStartToken, p.TypeEndToken, scopes);
            }

            if (decl.ReturnAttrExprRanges is not null)
            {
                foreach (var r in decl.ReturnAttrExprRanges)
                    ScanExprRange(analysis, r.Start, r.End, scopes);
            }
            if (decl.ReturnTypeStartToken >= 0)
                ScanExprRange(analysis, decl.ReturnTypeStartToken, decl.ReturnTypeEndToken, scopes);

            scopes.Push();
            foreach (var p in parameters)
            {
                _allIdentifiers.Add(p.Name);
                scopes.Declare(p.Name);
            }

            AnalyzeBlock(analysis, decl.Body!, scopes, pushScope: false);
            scopes.Pop();
        }

        private void AnalyzeBlock(DeclAnalysis analysis, BlockNode block, ScopeStack scopes, bool pushScope)
        {
            var modulePath = analysis.Module.Parsed.ModulePath;
            EnterDepth(modulePath);
            if (pushScope)
                scopes.Push();
            try
            {
                bool? prevTaken = null;

                foreach (var stmt in block.Statements)
                {
                    if (!EvaluateGuard(stmt.Guard, ref prevTaken, modulePath))
                    {
                        AddSkipTokens(analysis, stmt.StartToken, stmt.EndToken, trimTrailingHorizontalSpace: false);
                        continue;
                    }

                    AddStripAttrEdits(analysis, stmt.Guard);

                    switch (stmt)
                    {
                        case BlockStmtNode b:
                            AnalyzeBlock(analysis, b.Block, scopes, pushScope: true);
                            break;
                        case VarDeclStmtNode v:
                            // Initializer and type annotation resolve in the enclosing scope before the variable binds.
                            ScanExprRange(analysis, v.ExprStartToken, v.ExprEndToken, scopes);
                            if (v.DeclaredName is not null)
                            {
                                _allIdentifiers.Add(v.DeclaredName);
                                scopes.Declare(v.DeclaredName);
                            }
                            break;
                        case IfStmtNode ifs:
                            foreach (var br in ifs.Branches)
                            {
                                if (br.CondStart >= 0)
                                    ScanExprRange(analysis, br.CondStart, br.CondEnd, scopes);
                                AnalyzeBlock(analysis, br.Body, scopes, pushScope: true);
                            }
                            break;
                        case ForStmtNode fs:
                            scopes.Push();
                            try
                            {
                                if (fs.InitExprStart < fs.InitExprEnd)
                                    ScanExprRange(analysis, fs.InitExprStart, fs.InitExprEnd, scopes);
                                if (fs.InitVarName is not null)
                                {
                                    _allIdentifiers.Add(fs.InitVarName);
                                    scopes.Declare(fs.InitVarName);
                                }
                                if (fs.CondStart < fs.CondEnd)
                                    ScanExprRange(analysis, fs.CondStart, fs.CondEnd, scopes);
                                if (fs.UpdateStart < fs.UpdateEnd)
                                    ScanExprRange(analysis, fs.UpdateStart, fs.UpdateEnd, scopes);
                                AnalyzeBlock(analysis, fs.Body, scopes, pushScope: false);
                            }
                            finally
                            {
                                scopes.Pop();
                            }
                            break;
                        case WhileStmtNode ws:
                            ScanExprRange(analysis, ws.CondStart, ws.CondEnd, scopes);
                            AnalyzeBlock(analysis, ws.Body, scopes, pushScope: true);
                            break;
                        case LoopStmtNode ls:
                            AnalyzeBlock(analysis, ls.Body, scopes, pushScope: true);
                            break;
                        case SwitchStmtNode sw:
                            ScanExprRange(analysis, sw.ExprStart, sw.ExprEnd, scopes);
                            bool? clauseTaken = null;
                            foreach (var clause in sw.Clauses)
                            {
                                if (!EvaluateGuard(clause.Guard, ref clauseTaken, modulePath))
                                {
                                    AddSkipTokens(analysis, clause.StartToken, clause.EndToken, trimTrailingHorizontalSpace: false);
                                    continue;
                                }
                                AddStripAttrEdits(analysis, clause.Guard);
                                if (clause.SelectorStart < clause.SelectorEnd)
                                    ScanExprRange(analysis, clause.SelectorStart, clause.SelectorEnd, scopes);
                                AnalyzeBlock(analysis, clause.Body, scopes, pushScope: true);
                            }
                            break;
                        case SimpleStmtNode ss:
                            ScanExprRange(analysis, ss.ExprStart, ss.ExprEnd, scopes);
                            break;
                    }
                }
            }
            finally
            {
                if (pushScope)
                    scopes.Pop();
                _depth--;
            }
        }

        private void ScanExprRange(DeclAnalysis analysis, int start, int end, ScopeStack scopes)
        {
            var mod = analysis.Module;
            var parsed = mod.Parsed;
            EnterDepth(parsed.ModulePath);
            try
            {
                ScanExprRangeCore(analysis, start, end, scopes);
            }
            finally
            {
                _depth--;
            }
        }

        private void ScanExprRangeCore(DeclAnalysis analysis, int start, int end, ScopeStack scopes)
        {
            var mod = analysis.Module;
            var parsed = mod.Parsed;
            var tokens = parsed.Tokens;
            var i = start;

            while (i < end)
            {
                var tok = tokens[i];

                // Inline attribute inside a header/expression (for example, @diagnostic(...)).
                if (tok.Kind == TokenKind.At)
                {
                    i++;
                    if (i < end && tokens[i].Kind == TokenKind.Ident)
                    {
                        var attrName = tokens[i++].Text!;
                        if (i < end && tokens[i].Kind == TokenKind.LParen)
                        {
                            var argsStart = ++i;
                            var depth = 1;
                            while (i < end && depth > 0)
                            {
                                if (tokens[i].Kind == TokenKind.LParen) depth++;
                                else if (tokens[i].Kind == TokenKind.RParen) depth--;
                                i++;
                            }
                            if (attrName is not ("builtin" or "interpolate" or "diagnostic"))
                                ScanExprRange(analysis, argsStart, i - 1, scopes);
                        }
                    }
                    continue;
                }

                // Member access (.field / .xyz): skip the identifier immediately after '.'.
                if (tok.Kind == TokenKind.Dot)
                {
                    i++;
                    if (i < end && tokens[i].Kind == TokenKind.Ident)
                        i++;
                    continue;
                }

                if (tok.Kind != TokenKind.Ident)
                {
                    i++;
                    continue;
                }

                var ident = tok.Text!;
                _allIdentifiers.Add(ident);

                // Qualified path: a::b or a::b::c (including constants::name, model::Surface, package::..., super::...).
                if (i + 2 < end && tokens[i + 1].Kind == TokenKind.ColonColon && tokens[i + 2].Kind == TokenKind.Ident)
                {
                    var pathStart = i;
                    var segs = new List<string> { ident };
                    i++;
                    while (i + 1 < end && tokens[i].Kind == TokenKind.ColonColon && tokens[i + 1].Kind == TokenKind.Ident)
                    {
                        segs.Add(tokens[i + 1].Text!);
                        i += 2;
                    }
                    var pathEnd = i;

                    if (string.Equals(segs[0], "constants", StringComparison.Ordinal))
                    {
                        if (segs.Count != 2)
                        {
                            throw new InvalidOperationException(
                                $"Invalid link constant path '{string.Join("::", segs)}' in module '{parsed.ModulePath}'.");
                        }
                        var rc = parsed.ConstantRefs[pathStart];
                        if (rc.Value is null)
                        {
                            throw new InvalidOperationException(
                                $"Missing link constant 'constants::{rc.Name}' referenced in module '{parsed.ModulePath}'.");
                        }
                        var sChar = tokens[pathStart].Start;
                        var eChar = tokens[pathEnd - 1].End;
                        analysis.Edits.Add(new CharEdit(sChar, eChar, rc.Value, sChar));
                        continue;
                    }

                    var targetKey = ResolveQualifiedSymbol(mod, segs);
                    analysis.Refs.Add(new SymbolRef(pathStart, pathEnd, targetKey));
                    RecordShadowedLocals(targetKey, scopes);
                    continue;
                }

                // Skip WGSL ptr<address_space, T, access_mode> enumerant arguments while still scanning T.
                if (!scopes.Contains(ident) &&
                    string.Equals(ident, "ptr", StringComparison.Ordinal) &&
                    i + 1 < end && tokens[i + 1].Kind == TokenKind.LAngle)
                {
                    i = ScanPtrTemplate(analysis, i + 1, end, scopes);
                    continue;
                }

                // Skip WGSL texture_storage_*<format, access> enumerant arguments.
                if (!scopes.Contains(ident) &&
                    ident.StartsWith("texture_storage_", StringComparison.Ordinal) &&
                    i + 1 < end && tokens[i + 1].Kind == TokenKind.LAngle)
                {
                    i = SkipBalancedAngle(tokens, i + 1, end, _reservedEnumerants);
                    continue;
                }

                // Bare identifier: local variable > current module decl > imported symbol > WGSL builtin/keyword.
                if (!scopes.Contains(ident))
                {
                    if (mod.ActiveDeclIndexByName.TryGetValue(ident, out var localDeclIdx))
                    {
                        var targetKey = new DeclKey(parsed.ModulePath, localDeclIdx);
                        Enqueue(mod, localDeclIdx);
                        analysis.Refs.Add(new SymbolRef(i, i + 1, targetKey));
                    }
                    else if (mod.SymbolImports.TryGetValue(ident, out var imp))
                    {
                        var targetMod = GetActiveModule(imp.ModulePath)!;
                        if (!targetMod.ActiveDeclIndexByName.TryGetValue(imp.SymbolName, out var targetIdx))
                        {
                            throw new InvalidOperationException(
                                $"Symbol '{imp.SymbolName}' is not active in module '{imp.ModulePath}' (referenced from '{parsed.ModulePath}').");
                        }
                        var targetKey = new DeclKey(targetMod.Parsed.ModulePath, targetIdx);
                        Enqueue(targetMod, targetIdx);
                        analysis.Refs.Add(new SymbolRef(i, i + 1, targetKey));
                        if (!string.Equals(ident, imp.SymbolName, StringComparison.Ordinal))
                            RecordShadowedLocals(targetKey, scopes);
                    }
                }

                i++;
            }
        }

        private void ReserveVarTemplateEnumerants(WeslToken[] tokens, int start, int nameToken)
        {
            for (var i = start; i < nameToken; i++)
            {
                if (tokens[i].IsIdent("var") && i + 1 < nameToken && tokens[i + 1].Kind == TokenKind.LAngle)
                {
                    SkipBalancedAngle(tokens, i + 1, nameToken, _reservedEnumerants);
                    return;
                }
            }
        }

        private int ScanPtrTemplate(DeclAnalysis analysis, int angleStart, int end, ScopeStack scopes)
        {
            var tokens = analysis.Module.Parsed.Tokens;
            var i = angleStart + 1;
            var depth = 1;
            var argIndex = 0;
            var typeArgStart = -1;

            while (i < end && depth > 0)
            {
                var k = tokens[i].Kind;
                if (k == TokenKind.LAngle)
                {
                    if (++depth > WeslParser.MaxRecursionDepth)
                    {
                        throw new InvalidOperationException(
                            $"WESL link error in '{analysis.Module.Parsed.ModulePath}': maximum template depth ({WeslParser.MaxRecursionDepth}) exceeded.");
                    }
                }
                else if (k == TokenKind.RAngle)
                {
                    depth--;
                    if (depth == 0)
                    {
                        if (argIndex == 1 && typeArgStart >= 0)
                            ScanExprRange(analysis, typeArgStart, i, scopes);
                        return i + 1;
                    }
                }
                else if (k == TokenKind.Comma && depth == 1)
                {
                    if (argIndex == 1 && typeArgStart >= 0)
                        ScanExprRange(analysis, typeArgStart, i, scopes);
                    argIndex++;
                    if (argIndex == 1)
                        typeArgStart = i + 1;
                }
                else if (depth == 1 && argIndex != 1 && k == TokenKind.Ident)
                {
                    _reservedEnumerants.Add(tokens[i].Text!);
                }
                i++;
            }

            return i;
        }

        private static int SkipBalancedAngle(
            WeslToken[] tokens,
            int angleStart,
            int end,
            HashSet<string> reservedEnumerants)
        {
            var i = angleStart + 1;
            var depth = 1;
            while (i < end && depth > 0)
            {
                if (tokens[i].Kind == TokenKind.LAngle)
                {
                    if (++depth > WeslParser.MaxRecursionDepth)
                        throw new InvalidOperationException($"WESL link error: maximum template depth ({WeslParser.MaxRecursionDepth}) exceeded.");
                }
                else if (tokens[i].Kind == TokenKind.RAngle) depth--;
                else if (tokens[i].Kind == TokenKind.Ident) reservedEnumerants.Add(tokens[i].Text!);
                i++;
            }
            return i;
        }

        private DeclKey ResolveQualifiedSymbol(ActiveModule from, List<string> segs)
        {
            string[] abs;
            if (segs[0] is "package" or "super")
            {
                abs = ExpandRelativePath(from.Parsed, [.. segs]);
            }
            else if (from.ModuleAliases.TryGetValue(segs[0], out var prefix))
            {
                abs = new string[prefix.Length + segs.Count - 1];
                Array.Copy(prefix, abs, prefix.Length);
                for (var i = 1; i < segs.Count; i++)
                    abs[prefix.Length + i - 1] = segs[i];
            }
            else
            {
                abs = [.. segs];
            }

            if (abs.Length < 2)
            {
                throw new InvalidOperationException(
                    $"Qualified path '{string.Join("::", segs)}' in module '{from.Parsed.ModulePath}' does not name a symbol.");
            }

            var targetModPath = string.Join("::", abs, 0, abs.Length - 1);
            var symbolName = abs[^1];
            var targetMod = GetActiveModule(targetModPath)
                ?? throw new InvalidOperationException(
                    $"Cannot resolve module '{targetModPath}' in qualified path '{string.Join("::", segs)}' (referenced from '{from.Parsed.ModulePath}').");

            if (!targetMod.ActiveDeclIndexByName.TryGetValue(symbolName, out var targetIdx))
            {
                throw new InvalidOperationException(
                    $"Symbol '{symbolName}' was not found in active module '{targetMod.Parsed.ModulePath}' (referenced from '{from.Parsed.ModulePath}').");
            }

            Enqueue(targetMod, targetIdx);
            return new DeclKey(targetMod.Parsed.ModulePath, targetIdx);
        }

        private void RecordShadowedLocals(DeclKey target, ScopeStack scopes)
        {
            if (scopes.IsEmpty)
                return;
            if (!_shadowedByLocals.TryGetValue(target, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _shadowedByLocals[target] = set;
            }
            scopes.CopyInto(set);
        }

        private bool IsShadowed(DeclKey target, string candidate) =>
            _shadowedByLocals.TryGetValue(target, out var set) && set.Contains(candidate);

        private Dictionary<DeclKey, string> AssignMangledNames(ActiveModule root, List<DeclAnalysis> ordered)
        {
            var names = new Dictionary<DeclKey, string>(_analyses.Count);
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            var rootPath = root.Parsed.ModulePath;

            // Keep root module entry points and overrides intact first.
            foreach (var a in ordered)
            {
                if (!string.Equals(a.Module.Parsed.ModulePath, rootPath, StringComparison.Ordinal) || a.Decl.Name is null)
                    continue;
                if (a.Decl.IsEntryPoint || a.Decl.Kind == DeclKind.Override)
                {
                    var key = new DeclKey(rootPath, a.DeclIndex);
                    names[key] = a.Decl.Name;
                    assigned.Add(a.Decl.Name);
                }
            }

            // Avoid shadowing WGSL predeclared enumerants used in var<...>, ptr<...>, or texture_storage_*<...>.
            assigned.UnionWith(_reservedEnumerants);

            // Keep remaining root declarations unmangled unless shadowed at a qualified/aliased reference site.
            foreach (var a in ordered)
            {
                if (!string.Equals(a.Module.Parsed.ModulePath, rootPath, StringComparison.Ordinal) || a.Decl.Name is null)
                    continue;
                var key = new DeclKey(rootPath, a.DeclIndex);
                if (names.ContainsKey(key))
                    continue;
                var finalName = !assigned.Contains(a.Decl.Name) && !IsShadowed(key, a.Decl.Name)
                    ? a.Decl.Name
                    : AllocateUniqueName(a.Decl.Name, assigned);
                names[key] = finalName;
                assigned.Add(finalName);
            }

            // Minimal mangling for imported declarations: keep original name when unambiguous.
            foreach (var a in ordered)
            {
                var modPath = a.Module.Parsed.ModulePath;
                if (string.Equals(modPath, rootPath, StringComparison.Ordinal) || a.Decl.Name is null)
                    continue;
                var key = new DeclKey(modPath, a.DeclIndex);
                var finalName = !assigned.Contains(a.Decl.Name) && !IsShadowed(key, a.Decl.Name)
                    ? a.Decl.Name
                    : AllocateUniqueName(a.Decl.Name, assigned);
                names[key] = finalName;
                assigned.Add(finalName);
            }

            return names;
        }

        private string AllocateUniqueName(string baseName, HashSet<string> assigned)
        {
            for (var n = 1; ; n++)
            {
                var candidate = $"{baseName}_{n}";
                if (!assigned.Contains(candidate) && !_allIdentifiers.Contains(candidate))
                    return candidate;
            }
        }

        private ShaderSource Emit(
            ActiveModule root,
            List<DeclAnalysis> ordered,
            Dictionary<DeclKey, string> mangledNames)
        {
            var sb = new StringBuilder();
            var segments = new List<SourceSegment>();

            // Deduplicated global directives (enable / requires / diagnostic) emitted first.
            var seenDirectives = new HashSet<string>(StringComparer.Ordinal);
            foreach (var modPath in _moduleDiscoveryOrder)
            {
                var mod = _activeModules[modPath];
                foreach (var dir in mod.ActiveDirectives)
                {
                    foreach (var (key, text, srcStart) in dir.Entries)
                    {
                        if (!seenDirectives.Add(key))
                            continue;
                        var destStart = sb.Length;
                        sb.Append(text);
                        var isExact = srcStart + text.Length <= mod.Parsed.Source.Length &&
                            mod.Parsed.Source.AsSpan(srcStart, text.Length).SequenceEqual(text.AsSpan());
                        AppendSegment(segments, destStart, sb.Length, mod.Parsed, srcStart, isExact);
                        sb.Append('\n');
                    }
                }
            }

            for (var d = 0; d < ordered.Count; d++)
            {
                var analysis = ordered[d];
                var parsed = analysis.Module.Parsed;
                var tokens = parsed.Tokens;
                var decl = analysis.Decl;

                if (sb.Length > 0)
                    sb.Append('\n');

                if (decl.Name is not null)
                {
                    var key = new DeclKey(parsed.ModulePath, analysis.DeclIndex);
                    var finalName = mangledNames[key];
                    if (!string.Equals(finalName, decl.Name, StringComparison.Ordinal))
                    {
                        var nt = tokens[decl.NameToken];
                        analysis.Edits.Add(new CharEdit(nt.Start, nt.End, finalName, nt.Start));
                    }
                }

                foreach (var r in analysis.Refs)
                {
                    var finalName = mangledNames[r.Target];
                    var sTok = tokens[r.StartToken];
                    var eTok = tokens[r.EndToken - 1];
                    if (r.EndToken - r.StartToken > 1 || !string.Equals(sTok.Text, finalName, StringComparison.Ordinal))
                        analysis.Edits.Add(new CharEdit(sTok.Start, eTok.End, finalName, sTok.Start));
                }

                analysis.Edits.Sort(static (a, b) =>
                {
                    var c = a.StartChar.CompareTo(b.StartChar);
                    return c != 0 ? c : a.EndChar.CompareTo(b.EndChar);
                });

                var declStartChar = tokens[decl.StartToken].Start;
                var declEndChar = tokens[decl.EndToken - 1].End;
                var cursor = declStartChar;

                foreach (var edit in analysis.Edits)
                {
                    if (edit.StartChar > cursor)
                    {
                        var destStart = sb.Length;
                        sb.Append(parsed.Source, cursor, edit.StartChar - cursor);
                        AppendSegment(segments, destStart, sb.Length, parsed, cursor, isExactCopy: true);
                    }
                    if (edit.Replacement is not null)
                    {
                        var destStart = sb.Length;
                        sb.Append(edit.Replacement);
                        AppendSegment(segments, destStart, sb.Length, parsed, edit.SrcStart, isExactCopy: false);
                    }
                    cursor = Math.Max(cursor, edit.EndChar);
                }

                if (declEndChar > cursor)
                {
                    var destStart = sb.Length;
                    sb.Append(parsed.Source, cursor, declEndChar - cursor);
                    AppendSegment(segments, destStart, sb.Length, parsed, cursor, isExactCopy: true);
                }
                sb.Append('\n');
            }

            var trusted = _moduleDiscoveryOrder.Count > 0;
            foreach (var modPath in _moduleDiscoveryOrder)
            {
                var sep = modPath.IndexOf("::", StringComparison.Ordinal);
                var libName = sep < 0 ? modPath : modPath[..sep];
                if (!libraries.TryGetValue(libName, out var lib) || !lib.Trusted)
                {
                    trusted = false;
                    break;
                }
            }

            var code = sb.ToString();
            var segArray = segments.ToArray();
            var rootParsed = root.Parsed;
            return new ShaderSource(code, offset => Locate(segArray, rootParsed, code.Length, offset), trusted);
        }

        private static void AppendSegment(
            List<SourceSegment> segments,
            int destStart,
            int destEnd,
            ParsedModule module,
            int srcStart,
            bool isExactCopy)
        {
            if (destEnd <= destStart)
                return;

            if (isExactCopy && segments.Count > 0)
            {
                var prev = segments[^1];
                if (prev.IsExactCopy &&
                    ReferenceEquals(prev.Module, module) &&
                    prev.DestEnd == destStart &&
                    prev.SrcStart + (prev.DestEnd - prev.DestStart) == srcStart)
                {
                    segments[^1] = prev with { DestEnd = destEnd };
                    return;
                }
            }

            segments.Add(new SourceSegment(destStart, destEnd, module, srcStart, isExactCopy));
        }

        private static ShaderLocation Locate(
            SourceSegment[] segments,
            ParsedModule rootModule,
            int codeLength,
            int offset)
        {
            if (segments.Length == 0)
                return new ShaderLocation(rootModule.ModulePath, 1, 1);

            var clamped = Math.Clamp(offset, 0, codeLength);
            var lo = 0;
            var hi = segments.Length - 1;
            var best = -1;

            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var seg = segments[mid];
                if (clamped < seg.DestStart)
                {
                    hi = mid - 1;
                }
                else if (clamped >= seg.DestEnd)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    var srcOffset = seg.IsExactCopy
                        ? seg.SrcStart + (clamped - seg.DestStart)
                        : seg.SrcStart;
                    var (line, col) = WeslLexer.LocateOffset(seg.Module.LineStarts, srcOffset);
                    return new ShaderLocation(seg.Module.ModulePath, line, col);
                }
            }

            if (best >= 0)
            {
                var prev = segments[best];
                var srcOffset = prev.IsExactCopy
                    ? prev.SrcStart + (prev.DestEnd - prev.DestStart)
                    : prev.SrcStart;
                var (line, col) = WeslLexer.LocateOffset(prev.Module.LineStarts, srcOffset);
                return new ShaderLocation(prev.Module.ModulePath, line, col);
            }

            var first = segments[0];
            var (fLine, fCol) = WeslLexer.LocateOffset(first.Module.LineStarts, first.SrcStart);
            return new ShaderLocation(first.Module.ModulePath, fLine, fCol);
        }

        private static void AddStripAttrEdits(DeclAnalysis analysis, CondGuard guard)
        {
            foreach (var r in guard.StripAttrRanges)
                AddSkipTokens(analysis, r.Start, r.End, trimTrailingHorizontalSpace: true);
        }

        private static void AddSkipTokens(
            DeclAnalysis analysis,
            int startToken,
            int endToken,
            bool trimTrailingHorizontalSpace)
        {
            if (endToken <= startToken)
                return;
            var parsed = analysis.Module.Parsed;
            var startChar = parsed.Tokens[startToken].Start;
            var endChar = parsed.Tokens[endToken - 1].End;
            if (trimTrailingHorizontalSpace)
            {
                var src = parsed.Source;
                var declEnd = parsed.Tokens[analysis.Decl.EndToken - 1].End;
                while (endChar < declEnd && src[endChar] is ' ' or '\t')
                    endChar++;
            }
            analysis.Edits.Add(new CharEdit(startChar, endChar, null, startChar));
        }

        private bool EvaluateGuard(CondGuard guard, ref bool? prevBranchTaken, string modulePath)
        {
            switch (guard.Kind)
            {
                case CondKind.None:
                    prevBranchTaken = null;
                    return true;
                case CondKind.If:
                    var activeIf = guard.Expr!.Evaluate(conditions);
                    prevBranchTaken = activeIf;
                    return activeIf;
                case CondKind.Elif:
                    if (prevBranchTaken is null)
                        throw new InvalidOperationException($"@elif without preceding @if in module '{modulePath}'.");
                    if (prevBranchTaken.Value)
                        return false;
                    var activeElif = guard.Expr!.Evaluate(conditions);
                    prevBranchTaken = activeElif;
                    return activeElif;
                case CondKind.Else:
                    if (prevBranchTaken is null)
                        throw new InvalidOperationException($"@else without preceding @if in module '{modulePath}'.");
                    var activeElse = !prevBranchTaken.Value;
                    prevBranchTaken = null;
                    return activeElse;
                default:
                    return true;
            }
        }
    }

    private sealed class ScopeStack
    {
        private readonly List<HashSet<string>> _frames = [];

        public bool IsEmpty
        {
            get
            {
                for (var i = 0; i < _frames.Count; i++)
                {
                    if (_frames[i].Count > 0)
                        return false;
                }
                return true;
            }
        }

        public void Push() => _frames.Add(new HashSet<string>(StringComparer.Ordinal));

        public void Pop() => _frames.RemoveAt(_frames.Count - 1);

        public void Declare(string name) => _frames[^1].Add(name);

        public bool Contains(string name)
        {
            for (var i = _frames.Count - 1; i >= 0; i--)
            {
                if (_frames[i].Contains(name))
                    return true;
            }
            return false;
        }

        public void CopyInto(HashSet<string> target)
        {
            for (var i = 0; i < _frames.Count; i++)
                target.UnionWith(_frames[i]);
        }
    }
}
