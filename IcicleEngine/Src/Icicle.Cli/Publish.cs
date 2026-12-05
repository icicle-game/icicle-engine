using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Cli;

public enum PublishTarget
{
    Desktop,
    Web,
}

public enum PublishProfile
{
    Aot,
    Split,
}

/// <summary>Optional engine plugin subsystems linked into a published bundle.</summary>
public sealed record PublishFeatures(
    bool Audio = false,
    bool Physics = false,
    bool Ui = false,
    bool Fonts = false,
    bool Importers = false)
{
    public static PublishFeatures All(bool importers = false) =>
        new(Audio: true, Physics: true, Ui: true, Fonts: true, Importers: importers);
}

public sealed record PublishProcessResult(int ExitCode, string Stdout, string Stderr);

/// <summary>Executes an external build command (e.g. <c>dotnet publish</c>); injectable for tests.</summary>
public delegate Task<PublishProcessResult> PublishProcessRunner(
    string fileName,
    IReadOnlyList<string> args,
    string workingDirectory,
    CancellationToken cancellationToken);

public sealed record PublishProjectOptions
{
    public required string ProjectDir { get; init; }
    public PublishTarget Target { get; init; } = PublishTarget.Desktop;
    public required string OutDir { get; init; }
    public string? Name { get; init; }
    public bool Bake { get; init; } = true;
    /// <summary>Build packaging profile (<see cref="PublishProfile.Aot"/> or desktop-only <see cref="PublishProfile.Split"/>).</summary>
    public PublishProfile Profile { get; init; } = PublishProfile.Aot;
    /// <summary>Disables runtime JIT compilation for desktop split bundles (auto-enabled for iOS/tvOS/MacCatalyst RIDs).</summary>
    public bool NoJit { get; init; }
    /// <summary>Optional ECDSA NIST P-256 public key PEM embedded into split hosts for patch signature verification.</summary>
    public string? PublicKeyPem { get; init; }
    /// <summary>Optional positive 64-bit build timestamp stamped into <c>content/base-&lt;timestamp&gt;.icpak</c> (defaults to current UTC Unix ms).</summary>
    public long? BuildTimestamp { get; init; }
    /// <summary>Engine version string embedded into published hosts for pack compatibility checks; defaults to CLI version.</summary>
    public string? EngineVersion { get; init; }
    /// <summary>Enables WebAssembly threading (<c>WasmEnableThreads=true</c>) for Web targets.</summary>
    public bool Threads { get; init; }
    /// <summary>Forces linking <c>Icicle.Text.Fonts</c> and calling <c>BuiltInFonts.Register()</c> even without detected UI/text usage.</summary>
    public bool IncludeFonts { get; init; }
    public string? RuntimeIdentifier { get; init; }
    public string? RepoRoot { get; init; }
    public string? NativeBuildDir { get; init; }
    public IPlugin? GamePlugin { get; init; }
    public IReadOnlyList<PluginRef>? ExtraPlugins { get; init; }
    public PublishProcessRunner? RunProcess { get; init; }
}

public sealed record PublishProjectResult(
    PublishTarget Target,
    string OutputDir,
    string Entry,
    int BakedAssets,
    string Profile = "aot",
    long? BuildTimestamp = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["ok"] = true,
            ["target"] = Target == PublishTarget.Web ? "web" : "desktop",
            ["profile"] = Profile,
            ["outputDir"] = OutputDir,
            ["entry"] = Entry,
            ["bakedAssets"] = BakedAssets,
        };
        if (BuildTimestamp is { } ts)
            obj["buildTimestamp"] = ts;
        return obj;
    }
}

public sealed record NamedArtifact(string FileName, string SourcePath);

/// <summary>
/// Dual-target standalone Project publisher producing NativeAOT/self-contained Desktop bundles
/// and <c>Microsoft.NET.Sdk.WebAssembly</c> (Mono) static Web bundles with Baked Data.
/// </summary>
public static partial class Publish
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> CopyExcluded = new(StringComparer.Ordinal)
    {
        ".git",
        ".icicle",
        "content",
        "dist",
        "node_modules",
        "bin",
        "obj",
        "package.json",
        "bun.lock",
        "tsconfig.json",
    };

    private static readonly string[] DesktopBaseEngineProjects =
    [
        "Icicle.Core",
        "Icicle.Gpu",
        "Icicle.Text",
        "Icicle.Render",
        "Icicle.IO",
        "Icicle.WebGpu.Native",
        "Icicle.Host.Native",
        "Icicle.Host.Desktop",
    ];

    private static readonly string[] WebBaseEngineProjects =
    [
        "Icicle.Core",
        "Icicle.Gpu",
        "Icicle.Text",
        "Icicle.Render",
        "Icicle.Host.Browser",
    ];

    private static readonly string[] AudioCodeTokens =
    [
        "Icicle.Audio", "AudioPlugin", "AudioSource", "AudioListener", "AudioVolume", "AudioMixer", "icicle.audio",
    ];

    private static readonly string[] PhysicsCodeTokens =
    [
        "Icicle.Physics", "PhysicsPlugin", "JoltPhysics", "NavPlugin", "RigidBody", "Collider",
        "CharacterController", "PhysicsJoint", "PhysicsVolume", "NavAgent", "icicle.physics", "icicle.nav",
    ];

    private static readonly string[] UiCodeTokens =
    [
        "Icicle.UI", "UiPlugin", "UiRuntime", "icicle.ui",
    ];

    private static readonly string[] FontCodeTokens =
    [
        "Icicle.Text", "ScreenMessages", "TextEngine", "BuiltInFonts", "SystemParam.Screen", "Screen.Print",
    ];

    private static readonly string[] PhysicsSceneTokens =
    [
        "icicle.RigidBody", "icicle.Collider", "icicle.Velocity", "icicle.CharacterController",
        "icicle.CharacterMove", "icicle.PhysicsJoint", "icicle.PhysicsVolume", "icicle.BlockingVolume",
        "icicle.NavAgent", "icicle.NavBoundsVolume", "icicle.NavModifierVolume", "icicle.ConvexHull",
        "icicle.ExternalForce", "icicle.ExternalImpulse", "icicle.Gravity", "icicle.PhysicsSettings",
    ];

    public static string PlatformSlug()
    {
        if (OperatingSystem.IsWindows()) return "win";
        if (OperatingSystem.IsMacOS()) return "osx";
        return "linux";
    }

    public static string ArchSlug() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
    };

    public static string ResolveCurrentRid() => $"{PlatformSlug()}-{ArchSlug()}";

    public static string SharedLibFileName(string baseName)
    {
        if (OperatingSystem.IsWindows()) return $"{baseName}.dll";
        if (OperatingSystem.IsMacOS()) return $"lib{baseName}.dylib";
        return $"lib{baseName}.so";
    }

    /// <summary>Locates the engine source root containing <c>IcicleEngine.slnx</c> or <c>Src/Icicle.Core</c>.</summary>
    public static string? FindRepoRoot(string? startDir = null)
    {
        foreach (var seed in new[] { startDir, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrEmpty(seed)) continue;
            var dir = new DirectoryInfo(Path.GetFullPath(seed));
            for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")) ||
                    File.Exists(Path.Combine(dir.FullName, "Src", "Icicle.Core", "Icicle.Core.csproj")))
                {
                    return dir.FullName;
                }
                var nested = Path.Combine(dir.FullName, "IcicleEngine");
                if (File.Exists(Path.Combine(nested, "IcicleEngine.slnx")))
                    return nested;
            }
        }
        return null;
    }

    /// <summary>Collects required native desktop shared libraries alongside their missing filenames.</summary>
    public static (IReadOnlyList<NamedArtifact> Found, IReadOnlyList<string> Missing) FindNativeLibraries(
        string? repoRoot = null,
        string? nativeBuildDir = null,
        bool includePhysics = false)
    {
        var specs = new List<(string BaseName, string? EnvVar)>(4)
        {
            ("wgpu_native", "ICICLE_WGPU_NATIVE_LIB"),
            ("icicle_desktop", "ICICLE_DESKTOP_ADDON"),
            ("icicle_text", "ICICLE_TEXT_LIB"),
        };
        if (includePhysics)
            specs.Add(("icicle_jolt", "ICICLE_JOLT_LIB"));

        var searchDirs = new List<string>();
        void AddDir(string? d)
        {
            if (!string.IsNullOrEmpty(d) && Directory.Exists(d) && !searchDirs.Contains(d, StringComparer.Ordinal))
                searchDirs.Add(d);
        }

        AddDir(nativeBuildDir);
        foreach (var (_, env) in specs)
        {
            if (env is null) continue;
            var val = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrEmpty(val) && File.Exists(val))
                AddDir(Path.GetDirectoryName(Path.GetFullPath(val)));
        }
        if (!string.IsNullOrEmpty(repoRoot))
        {
            AddDir(Path.Combine(repoRoot, "Native", "Build"));
            AddDir(Path.Combine(repoRoot, "Native", "Build", "Release"));
        }
        AddDir(AppContext.BaseDirectory);

        var found = new List<NamedArtifact>(specs.Count);
        var missing = new List<string>();
        foreach (var (baseName, envVar) in specs)
        {
            var fileName = SharedLibFileName(baseName);
            string? resolved = null;
            if (envVar is not null)
            {
                var fromEnv = Environment.GetEnvironmentVariable(envVar);
                if (!string.IsNullOrEmpty(fromEnv) && File.Exists(fromEnv))
                    resolved = Path.GetFullPath(fromEnv);
            }
            if (resolved is null)
            {
                foreach (var dir in searchDirs)
                {
                    var candidate = Path.Combine(dir, fileName);
                    if (File.Exists(candidate))
                    {
                        resolved = candidate;
                        break;
                    }
                }
            }
            if (resolved is not null)
                found.Add(new NamedArtifact(fileName, resolved));
            else
                missing.Add(fileName);
        }
        return (found, missing);
    }

    /// <summary>Collects third-party native license files from the engine repository.</summary>
    public static IReadOnlyList<NamedArtifact> FindLicenseFiles(string? repoRoot, bool includePhysics = false)
    {
        if (string.IsNullOrEmpty(repoRoot)) return [];
        var candidates = new List<string>
        {
            Path.Combine(repoRoot, "Native", "WebGpu", "LICENSE.wgpu-native-APACHE"),
            Path.Combine(repoRoot, "Native", "WebGpu", "LICENSE.wgpu-native-MIT"),
            Path.Combine(repoRoot, "Native", "Desktop", "Licenses", "GLFW-Zlib.txt"),
            Path.Combine(repoRoot, "Native", "Desktop", "Licenses", "miniaudio-MIT-0.txt"),
            Path.Combine(repoRoot, "Native", "Text", "Licenses", "FTL.txt"),
            Path.Combine(repoRoot, "Native", "Text", "Licenses", "HarfBuzz-MIT.txt"),
            Path.Combine(repoRoot, "Native", "Text", "Licenses", "Lucide-ISC.txt"),
            Path.Combine(repoRoot, "Native", "Text", "Licenses", "OFL-1.1-Inter.txt"),
            Path.Combine(repoRoot, "Native", "Text", "Licenses", "OFL-1.1-JetBrainsMono.txt"),
            Path.Combine(repoRoot, "Native", "Text", "Licenses", "OFL-1.1-NotoSansSC.txt"),
        };
        if (includePhysics)
            candidates.Add(Path.Combine(repoRoot, "Native", "Jolt", "Licenses", "JoltPhysics-MIT.txt"));

        var result = new List<NamedArtifact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                var name = Path.GetFileName(path);
                if (seen.Add(name))
                    result.Add(new NamedArtifact(name, path));
            }
        }
        return result;
    }

    /// <summary>Collects sorted <c>.cs</c> source files inside <paramref name="codeDir"/>.</summary>
    public static IReadOnlyList<string> CollectCSharpSources(string codeDir)
    {
        if (!Directory.Exists(codeDir)) return [];
        var list = new List<string>();
        WalkCs(codeDir, list);
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static void WalkCs(string dir, List<string> results)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            if (entry is DirectoryInfo sub)
            {
                if (!AssetId.IsPassedOver(sub.Name) && sub.Name is not ("bin" or "obj"))
                    WalkCs(sub.FullName, results);
            }
            else if (entry is FileInfo f && f.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(f.FullName);
            }
        }
    }

    /// <summary>
    /// Conservatively detects which optional engine plugins and embedded fonts a Project uses by
    /// inspecting its <c>.cs</c> sources and <c>.scene</c> files.
    /// </summary>
    public static PublishFeatures DetectFeatures(
        IReadOnlyList<string> sourceFiles,
        string? assetsDir = null,
        bool includeImporters = false,
        bool includeFonts = false)
    {
        var audio = false;
        var physics = false;
        var ui = false;
        var fonts = includeFonts;

        foreach (var file in sourceFiles)
        {
            if (!File.Exists(file)) continue;
            var text = File.ReadAllText(file, Encoding.UTF8);
            if (!audio && ContainsAny(text, AudioCodeTokens)) audio = true;
            if (!physics && ContainsAny(text, PhysicsCodeTokens)) physics = true;
            if (!ui && ContainsAny(text, UiCodeTokens)) ui = true;
            if (!fonts && ContainsAny(text, FontCodeTokens)) fonts = true;
            if (audio && physics && ui && fonts) break;
        }

        if (!string.IsNullOrEmpty(assetsDir) && Directory.Exists(assetsDir) && !(audio && physics && ui))
        {
            foreach (var sceneFile in Directory.EnumerateFiles(assetsDir, "*.scene", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(sceneFile, Encoding.UTF8);
                if (!audio && (text.Contains("icicle.Audio", StringComparison.Ordinal) || text.Contains("icicle.audio:", StringComparison.Ordinal)))
                    audio = true;
                if (!physics && ContainsAny(text, PhysicsSceneTokens))
                    physics = true;
                if (!ui && (text.Contains("icicle.Ui", StringComparison.Ordinal) || text.Contains("icicle.ui", StringComparison.Ordinal)))
                    ui = true;
                if (audio && physics && ui) break;
            }
        }

        if (ui)
            fonts = true;

        return new PublishFeatures(audio, physics, ui, fonts, includeImporters);
    }

    private static bool ContainsAny(string text, string[] tokens)
    {
        foreach (var token in tokens)
        {
            if (text.Contains(token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Discovers a zero-reflection C# expression creating the Project's Game <see cref="IPlugin"/>
    /// (<c>CreatePlugin()</c>, <c>Default</c>, or parameterless constructor) so generated published
    /// entry points remain fully NativeAOT-compatible.
    /// </summary>
    public static string DiscoverGameEntryExpression(
        IReadOnlyList<string> sourceFiles,
        string? entryScriptPath = null) =>
        RoslynGameLoader.DiscoverEntryExpression(sourceFiles, entryScriptPath);

    private static readonly HashSet<string> EngineAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Icicle.Audio.dll",
        "Icicle.Core.dll",
        "Icicle.Editor.dll",
        "Icicle.Generators.dll",
        "Icicle.Gpu.dll",
        "Icicle.Host.Browser.dll",
        "Icicle.Host.Desktop.dll",
        "Icicle.Host.Native.dll",
        "Icicle.IO.dll",
        "Icicle.Importers.dll",
        "Icicle.Physics.Jolt.dll",
        "Icicle.Physics.dll",
        "Icicle.Render.dll",
        "Icicle.Text.Fonts.dll",
        "Icicle.Text.dll",
        "Icicle.UI.dll",
        "Icicle.WebGpu.Native.dll",
        "icicle.dll",
    };

    /// <summary>Returns <see langword="true"/> for Apple interpreter-only RIDs where runtime JIT must be disabled.</summary>
    public static bool IsNoJitRid(string rid) =>
        !string.IsNullOrEmpty(rid) &&
        (rid.Equals("ios", StringComparison.OrdinalIgnoreCase) ||
         rid.StartsWith("ios-", StringComparison.OrdinalIgnoreCase) ||
         rid.Equals("iossimulator", StringComparison.OrdinalIgnoreCase) ||
         rid.StartsWith("iossimulator-", StringComparison.OrdinalIgnoreCase) ||
         rid.Equals("maccatalyst", StringComparison.OrdinalIgnoreCase) ||
         rid.StartsWith("maccatalyst-", StringComparison.OrdinalIgnoreCase) ||
         rid.Equals("tvos", StringComparison.OrdinalIgnoreCase) ||
         rid.StartsWith("tvos-", StringComparison.OrdinalIgnoreCase) ||
         rid.Equals("tvossimulator", StringComparison.OrdinalIgnoreCase) ||
         rid.StartsWith("tvossimulator-", StringComparison.OrdinalIgnoreCase));

    private const int MaxProjectRefDepth = 16;

    /// <summary>
    /// Discovers direct and transitive non-engine, non-analyzer <c>&lt;ProjectReference&gt;</c> paths declared by top-level <c>.csproj</c> files in <paramref name="projectDir"/>.
    /// Rejects DTD/XXE XML and symbolic links.
    /// </summary>
    public static IReadOnlyList<string> DiscoverUserProjectReferences(string projectDir, string repoRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectDir);
        ArgumentException.ThrowIfNullOrEmpty(repoRoot);
        var fullProjectDir = Path.GetFullPath(projectDir);
        if (!Directory.Exists(fullProjectDir))
            return [];

        var engineRoot = EnsureTrailingSeparator(Path.GetFullPath(repoRoot));
        var engineSrcRoot = EnsureTrailingSeparator(Path.GetFullPath(Path.Combine(repoRoot, "Src")));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var xmlSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };

        var discovered = new SortedSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var queue = new Queue<(string Path, int Depth)>();

        foreach (var file in new DirectoryInfo(fullProjectDir)
                     .EnumerateFiles("*.csproj", SearchOption.TopDirectoryOnly)
                     .OrderBy(static f => f.Name, StringComparer.Ordinal))
        {
            if (file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Project file \"{file.Name}\" must not be a symbolic link.");
            if (visited.Add(file.FullName))
                queue.Enqueue((file.FullName, 0));
        }

        while (queue.Count > 0)
        {
            var (csprojPath, depth) = queue.Dequeue();
            if (depth >= MaxProjectRefDepth)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Project reference nesting exceeds maximum depth ({MaxProjectRefDepth}).");

            XDocument doc;
            try
            {
                using var stream = File.OpenRead(csprojPath);
                using var reader = XmlReader.Create(stream, xmlSettings);
                doc = XDocument.Load(reader);
            }
            catch (XmlException ex)
            {
                throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid XML in project file \"{Path.GetFileName(csprojPath)}\": {ex.Message}");
            }

            var baseDir = Path.GetDirectoryName(csprojPath)!;
            foreach (var elem in doc.Descendants())
            {
                if (!string.Equals(elem.Name.LocalName, "ProjectReference", StringComparison.Ordinal))
                    continue;
                var refOut = elem.Attribute("ReferenceOutputAssembly")?.Value
                    ?? elem.Elements().FirstOrDefault(static e => string.Equals(e.Name.LocalName, "ReferenceOutputAssembly", StringComparison.Ordinal))?.Value;
                if (string.Equals(refOut?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
                    continue;

                var include = elem.Attribute("Include")?.Value?.Trim();
                if (string.IsNullOrEmpty(include))
                    continue;
                var expanded = include.Replace("$(IcicleEngineRoot)", engineRoot, StringComparison.Ordinal);
                var normalized = expanded.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var resolved = Path.GetFullPath(Path.IsPathRooted(normalized) ? normalized : Path.Combine(baseDir, normalized));
                if (resolved.StartsWith(engineSrcRoot, cmp))
                    continue;
                if (!File.Exists(resolved))
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Referenced project \"{include}\" does not exist.");

                var refInfo = new FileInfo(resolved);
                if (refInfo.LinkTarget is not null || (refInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Referenced project \"{include}\" must not be a symbolic link.");

                discovered.Add(resolved);
                if (visited.Add(resolved))
                    queue.Enqueue((resolved, depth + 1));
            }
        }

        return discovered.ToArray();
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    /// <summary>Generates the temporary self-contained NativeAOT Desktop <c>.csproj</c>.</summary>
    public static string GenerateDesktopCsproj(
        string assemblyName,
        string repoRoot,
        string codeDir,
        IReadOnlyList<string> sourceFiles,
        bool includeImporters = false,
        PublishFeatures? features = null,
        IReadOnlyList<string>? userProjectRefs = null)
    {
        var feat = features ?? PublishFeatures.All(includeImporters);
        if (includeImporters && !feat.Importers)
            feat = feat with { Importers = true };

        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <OutputType>Exe</OutputType>");
        sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
        sb.AppendLine("    <LangVersion>latest</LangVersion>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        sb.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
        sb.AppendLine($"    <AssemblyName>{EscapeMsBuildXml(assemblyName)}</AssemblyName>");
        sb.AppendLine("    <StartupObject>Icicle.Published.Program</StartupObject>");
        sb.AppendLine("    <InvariantGlobalization>true</InvariantGlobalization>");
        sb.AppendLine("    <DebuggerSupport>false</DebuggerSupport>");
        sb.AppendLine("    <EventSourceSupport>false</EventSourceSupport>");
        sb.AppendLine("    <PublishAot>true</PublishAot>");
        sb.AppendLine("    <StripSymbols>true</StripSymbols>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, repoRoot, DesktopBaseEngineProjects, feat);
        AppendUserProjectReferences(sb, userProjectRefs);
        sb.AppendLine("  </ItemGroup>");
        AppendSourceIncludes(sb, codeDir, sourceFiles);
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>Generates the pure-IL customer game library <c>.csproj</c> (<c>&lt;Name&gt;.Game.dll</c>) for desktop split mode.</summary>
    public static string GenerateDesktopSplitGameCsproj(
        string assemblyName,
        string repoRoot,
        string codeDir,
        IReadOnlyList<string> sourceFiles,
        PublishFeatures? features = null,
        IReadOnlyList<string>? userProjectRefs = null)
    {
        var feat = features ?? PublishFeatures.All(importers: false);
        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <OutputType>Library</OutputType>");
        sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
        sb.AppendLine("    <LangVersion>latest</LangVersion>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        sb.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
        sb.AppendLine($"    <AssemblyName>{EscapeMsBuildXml(assemblyName)}.Game</AssemblyName>");
        sb.AppendLine("    <PublishReadyToRun>false</PublishReadyToRun>");
        sb.AppendLine("    <DebugType>none</DebugType>");
        sb.AppendLine("    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, repoRoot, DesktopBaseEngineProjects, feat);
        AppendUserProjectReferences(sb, userProjectRefs);
        sb.AppendLine("  </ItemGroup>");
        AppendSourceIncludes(sb, codeDir, sourceFiles);
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>Generates the ReadyToRun self-contained host <c>.csproj</c> (without customer assemblies) for desktop split mode.</summary>
    public static string GenerateDesktopSplitHostCsproj(
        string assemblyName,
        string repoRoot,
        bool noJit = false,
        PublishFeatures? features = null)
    {
        var feat = features ?? PublishFeatures.All(importers: false);
        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <OutputType>Exe</OutputType>");
        sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
        sb.AppendLine("    <LangVersion>latest</LangVersion>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        sb.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
        sb.AppendLine($"    <AssemblyName>{EscapeMsBuildXml(assemblyName)}</AssemblyName>");
        sb.AppendLine("    <StartupObject>Icicle.Published.Program</StartupObject>");
        sb.AppendLine("    <InvariantGlobalization>true</InvariantGlobalization>");
        sb.AppendLine("    <DebuggerSupport>false</DebuggerSupport>");
        sb.AppendLine("    <EventSourceSupport>false</EventSourceSupport>");
        sb.AppendLine("    <SelfContained>true</SelfContained>");
        sb.AppendLine("    <PublishReadyToRun>true</PublishReadyToRun>");
        sb.AppendLine("    <PublishSingleFile>false</PublishSingleFile>");
        sb.AppendLine("    <PublishTrimmed>false</PublishTrimmed>");
        if (noJit)
        {
            sb.AppendLine("    <UseMonoRuntime>false</UseMonoRuntime>");
            sb.AppendLine("    <UseInterpreter>true</UseInterpreter>");
            sb.AppendLine("    <DynamicCodeSupport>false</DynamicCodeSupport>");
            sb.AppendLine("    <TieredCompilation>false</TieredCompilation>");
        }
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        sb.AppendLine($"    <PublishReadyToRunExclude Include=\"{EscapeMsBuildXml(assemblyName)}.dll\" />");
        if (noJit)
            sb.AppendLine("    <RuntimeHostConfigurationOption Include=\"System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled\" Value=\"false\" />");
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, repoRoot, DesktopBaseEngineProjects, feat);
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>Generates the desktop split-mode entry point that loads verified pure-IL customer assemblies and assets through <see cref="ContentPackStore"/>.</summary>
    public static string GenerateDesktopSplitProgram(
        string appTitle,
        string engineVersion,
        string? publicKeyPem = null,
        bool noJit = false,
        PublishFeatures? features = null,
        string? basePackHeaderSha256 = null)
    {
        var feat = features ?? PublishFeatures.All(importers: false);
        var usings = new StringBuilder();
        if (feat.Audio) usings.Append("using Icicle.Audio;\n");
        if (feat.Physics) usings.Append("using Icicle.Physics;\nusing Icicle.Physics.Jolt;\n");
        if (feat.Fonts && !feat.Ui) usings.Append("using Icicle.Text.Fonts;\n");
        if (feat.Ui) usings.Append("using Icicle.UI;\n");

        var extraLines = new StringBuilder();
        extraLines.Append("            PluginRef.From(split.AssetPlugin),\n");
        extraLines.Append("            RenderPlugins.Default,\n");
        if (feat.Audio) extraLines.Append("            AudioPlugin.Instance,\n");
        if (feat.Physics)
        {
            extraLines.Append("            PhysicsPlugin.Instance,\n");
            extraLines.Append("            JoltPhysicsPlugin.Instance,\n");
        }
        if (feat.Ui) extraLines.Append("            UiPlugin.Plugin,\n");

        var fontReg = feat.Fonts && !feat.Ui ? "        BuiltInFonts.Register();\n" : string.Empty;
        var safeTitle = ToSafeStringLiteral(appTitle);
        var safeEngineVer = ToSafeStringLiteral(engineVersion);
        var safePubKey = string.IsNullOrWhiteSpace(publicKeyPem) ? "null" : ToSafeStringLiteral(publicKeyPem);
        var safeBaseHash = string.IsNullOrWhiteSpace(basePackHeaderSha256) ? "null" : ToSafeStringLiteral(basePackHeaderSha256);
        var noJitLit = noJit ? "true" : "false";
        return $$"""
            using System.Globalization;
            using System.Runtime.InteropServices;
            {{usings}}using Icicle.Core;
            using Icicle.Gpu;
            using Icicle.Host.Desktop;
            using Icicle.Host.Native;
            using Icicle.Render.Extract;

            namespace Icicle.Published;

            public static class Program
            {
                public static async Task<int> Main(string[] args)
                {
                    var headless = false;
                    var software = false;
                    int? maxFrames = null;
                    double? fixedDt = null;
                    var width = 1280;
                    var height = 720;
                    var title = {{safeTitle}};
                    var upscaler = "auto";
                    string? scene = null;
                    string? patchDir = null;

                    for (var i = 0; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "-h":
                            case "--help":
                                Console.WriteLine($"{title}\nOptions: --headless --software --adapter <hardware|software> --frames <n> --dt <sec> --width <px> --height <px> --title <text> --upscaler <mode> --scene <path> --patch-dir <dir>");
                                return 0;
                            case "--headless": headless = true; break;
                            case "--software": software = true; break;
                            case "--adapter" when i + 1 < args.Length:
                                software = string.Equals(args[++i], "software", StringComparison.Ordinal);
                                break;
                            case "--frames" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var f):
                                maxFrames = f;
                                break;
                            case "--dt" when i + 1 < args.Length && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0:
                                fixedDt = d;
                                break;
                            case "--width" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var w) && w > 0:
                                width = w;
                                break;
                            case "--height" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h > 0:
                                height = h;
                                break;
                            case "--title" when i + 1 < args.Length:
                                title = args[++i];
                                break;
                            case "--upscaler" when i + 1 < args.Length:
                                upscaler = args[++i];
                                break;
                            case "--scene" when i + 1 < args.Length:
                                scene = args[++i];
                                break;
                            case "--patch-dir" when i + 1 < args.Length:
                                patchDir = args[++i];
                                break;
                        }
                    }

                    using var cts = new CancellationTokenSource();
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
                    using var sigTerm = OperatingSystem.IsWindows()
                        ? null
                        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; cts.Cancel(); });

            {{fontReg}}        var bundleDir = AppContext.BaseDirectory;
                    using var split = await ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
                    {
                        BundleDir = bundleDir,
                        PatchDir = patchDir,
                        EngineVersion = {{safeEngineVer}},
                        PublicKeyPem = {{safePubKey}},
                        BasePackHeaderSha256 = {{safeBaseHash}},
                        NoJit = {{noJitLit}},
                    }, cts.Token).ConfigureAwait(false);

                    var sceneDoc = await split.ReadSceneAsync(scene, cts.Token).ConfigureAwait(false);
                    IReadOnlyList<PluginRef> extras =
                    [
            {{extraLines}}        ];

                    var launch = new AppLaunchInputs
                    {
                        GamePlugin = split.Game,
                        Mounts = [],
                        Baked = true,
                        Root = split.Project.Root,
                        SceneDocument = sceneDoc,
                        Mode = AppMode.Play,
                        GpuAdapter = software ? GpuAdapterPreference.Software : GpuAdapterPreference.Hardware,
                        ExtraPlugins = extras,
                        WrapHost = NativeRenderHostAdapter.Wrap,
                    };

                    await DesktopDriver.RunAsync(new RunDesktopAppOptions
                    {
                        MaxFrames = maxFrames,
                        Host = new DesktopAppHostOptions
                        {
                            App = launch,
                            FixedDt = fixedDt,
                            Upscaler = upscaler,
                            WatchCode = false,
                            Window = new DesktopWindowOptions
                            {
                                Title = title,
                                Width = width,
                                Height = height,
                                Headless = headless,
                            },
                        },
                    }, cts.Token).ConfigureAwait(false);
                    return 0;
                }
            }
            """;
    }

    /// <summary>Generates the static Desktop entry point supporting both windowed and <c>--headless</c> runs.</summary>
    public static string GenerateDesktopProgram(
        string gameExpr,
        string appTitle,
        bool includeImporters = false,
        PublishFeatures? features = null,
        string? engineVersion = null)
    {
        var feat = features ?? PublishFeatures.All(includeImporters);
        if (includeImporters && !feat.Importers)
            feat = feat with { Importers = true };

        var baked = !feat.Importers;
        var usings = new StringBuilder();
        if (feat.Audio) usings.Append("using Icicle.Audio;\n");
        if (feat.Importers) usings.Append("using Icicle.Importers;\n");
        if (feat.Physics) usings.Append("using Icicle.Physics;\nusing Icicle.Physics.Jolt;\n");
        if (feat.Fonts && !feat.Ui) usings.Append("using Icicle.Text.Fonts;\n");
        if (feat.Ui) usings.Append("using Icicle.UI;\n");

        var extraLines = new StringBuilder();
        if (baked) extraLines.Append("            PluginRef.From(bundle.AssetPlugin),\n");
        extraLines.Append("            RenderPlugins.Default,\n");
        if (feat.Audio) extraLines.Append("            AudioPlugin.Instance,\n");
        if (feat.Physics)
        {
            extraLines.Append("            PhysicsPlugin.Instance,\n");
            extraLines.Append("            JoltPhysicsPlugin.Instance,\n");
        }
        if (feat.Ui) extraLines.Append("            UiPlugin.Plugin,\n");
        if (feat.Importers) extraLines.Append("            ImportersPlugin.Instance,\n");

        var fontReg = feat.Fonts && !feat.Ui ? "        BuiltInFonts.Register();\n" : string.Empty;
        var safeTitle = ToSafeStringLiteral(appTitle);
        var safeEngineVer = string.IsNullOrWhiteSpace(engineVersion) ? "null" : ToSafeStringLiteral(engineVersion);
        var patchFlagHelp = baked ? " --patch-dir <dir>" : string.Empty;
        var patchDirDecl = baked ? "        string? patchDir = null;\n" : string.Empty;
        var patchDirCase = baked
            ? "                case \"--patch-dir\" when i + 1 < args.Length:\n                    patchDir = args[++i];\n                    break;\n"
            : string.Empty;
        var openAndLaunch = baked
            ? $$"""
                    using var bundle = await ContentPackStore.OpenPackBundleAsync(
                        bundleDir,
                        game,
                        patchDir: patchDir,
                        engineVersion: {{safeEngineVer}},
                        cancellationToken: cts.Token).ConfigureAwait(false);
                    var sceneDoc = await bundle.ReadSceneAsync(scene, cts.Token).ConfigureAwait(false);
                    IReadOnlyList<PluginRef> extras =
                    [
            {{extraLines}}        ];

                    var launch = new AppLaunchInputs
                    {
                        GamePlugin = bundle.Game,
                        Mounts = [],
                        Baked = true,
                        Root = bundle.Project.Root,
                        SceneDocument = sceneDoc,
                        Mode = AppMode.Play,
                        GpuAdapter = software ? GpuAdapterPreference.Software : GpuAdapterPreference.Hardware,
                        ExtraPlugins = extras,
                        WrapHost = NativeRenderHostAdapter.Wrap,
                    };
            """
            : $$"""
                    var bundled = await GameLoader.OpenBundledProjectAsync(bundleDir, game, baked: false, cancellationToken: cts.Token).ConfigureAwait(false);
                    IReadOnlyList<PluginRef> extras =
                    [
            {{extraLines}}        ];

                    var launch = new AppLaunchInputs
                    {
                        GamePlugin = bundled.Game,
                        Mounts = bundled.Mounts,
                        Baked = bundled.Project.Baked,
                        Root = bundled.Project.Root,
                        ScenePath = scene is null ? bundled.StartSceneFile : GameLoader.SceneFileOf(bundled.Project, scene),
                        Mode = AppMode.Play,
                        GpuAdapter = software ? GpuAdapterPreference.Software : GpuAdapterPreference.Hardware,
                        ExtraPlugins = extras,
                        WrapHost = NativeRenderHostAdapter.Wrap,
                    };
            """;

        return $$"""
            using System.Globalization;
            using System.Runtime.InteropServices;
            {{usings}}using Icicle.Core;
            using Icicle.Gpu;
            using Icicle.Host.Desktop;
            using Icicle.Host.Native;
            using Icicle.Render.Extract;

            namespace Icicle.Published;

            public static class Program
            {
                public static async Task<int> Main(string[] args)
                {
                    var headless = false;
                    var software = false;
                    int? maxFrames = null;
                    double? fixedDt = null;
                    var width = 1280;
                    var height = 720;
                    var title = {{safeTitle}};
                    var upscaler = "auto";
                    string? scene = null;
            {{patchDirDecl}}
                    for (var i = 0; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "-h":
                            case "--help":
                                Console.WriteLine($"{title}\nOptions: --headless --software --adapter <hardware|software> --frames <n> --dt <sec> --width <px> --height <px> --title <text> --upscaler <mode> --scene <path>{{patchFlagHelp}}");
                                return 0;
                            case "--headless": headless = true; break;
                            case "--software": software = true; break;
                            case "--adapter" when i + 1 < args.Length:
                                software = string.Equals(args[++i], "software", StringComparison.Ordinal);
                                break;
                            case "--frames" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var f):
                                maxFrames = f;
                                break;
                            case "--dt" when i + 1 < args.Length && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0:
                                fixedDt = d;
                                break;
                            case "--width" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var w) && w > 0:
                                width = w;
                                break;
                            case "--height" when i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h > 0:
                                height = h;
                                break;
                            case "--title" when i + 1 < args.Length:
                                title = args[++i];
                                break;
                            case "--upscaler" when i + 1 < args.Length:
                                upscaler = args[++i];
                                break;
                            case "--scene" when i + 1 < args.Length:
                                scene = args[++i];
                                break;
            {{patchDirCase}}            }
                    }

                    using var cts = new CancellationTokenSource();
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
                    using var sigTerm = OperatingSystem.IsWindows()
                        ? null
                        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; cts.Cancel(); });

            {{fontReg}}        var bundleDir = AppContext.BaseDirectory;
                    var game = {{gameExpr}};
            {{openAndLaunch}}

                    await DesktopDriver.RunAsync(new RunDesktopAppOptions
                    {
                        MaxFrames = maxFrames,
                        Host = new DesktopAppHostOptions
                        {
                            App = launch,
                            FixedDt = fixedDt,
                            Upscaler = upscaler,
                            WatchCode = false,
                            Window = new DesktopWindowOptions
                            {
                                Title = title,
                                Width = width,
                                Height = height,
                                Headless = headless,
                            },
                        },
                    }, cts.Token).ConfigureAwait(false);
                    return 0;
                }
            }
            """;
    }

    /// <summary>
    /// Generates the temporary <c>Microsoft.NET.Sdk.WebAssembly</c> <c>.csproj</c> using full LLVM Wasm AOT compilation.
    /// Intentionally omits <c>&lt;RuntimeIdentifier&gt;</c> per SDK requirements.
    /// </summary>
    public static string GenerateWebCsproj(
        string assemblyName,
        string repoRoot,
        string codeDir,
        IReadOnlyList<string> sourceFiles,
        bool includeImporters = false,
        PublishProfile profile = PublishProfile.Aot,
        bool threads = false,
        PublishFeatures? features = null,
        IReadOnlyList<string>? userProjectRefs = null)
    {
        if (profile != PublishProfile.Aot)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "Web publishing only supports full AOT mode (--profile aot).");

        var feat = features ?? PublishFeatures.All(includeImporters);
        if (includeImporters && !feat.Importers)
            feat = feat with { Importers = true };

        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk.WebAssembly\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
        sb.AppendLine("    <LangVersion>latest</LangVersion>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        sb.AppendLine("    <UseMonoRuntime>true</UseMonoRuntime>");
        sb.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
        sb.AppendLine("    <OverrideHtmlAssetPlaceholders>true</OverrideHtmlAssetPlaceholders>");
        sb.AppendLine("    <InvariantGlobalization>true</InvariantGlobalization>");
        sb.AppendLine("    <DebuggerSupport>false</DebuggerSupport>");
        sb.AppendLine("    <EventSourceSupport>false</EventSourceSupport>");
        sb.AppendLine("    <PublishTrimmed>true</PublishTrimmed>");
        sb.AppendLine("    <RunAOTCompilation>true</RunAOTCompilation>");
        sb.AppendLine("    <WasmStripILAfterAOT>true</WasmStripILAfterAOT>");
        if (threads)
            sb.AppendLine("    <WasmEnableThreads>true</WasmEnableThreads>");
        sb.AppendLine($"    <AssemblyName>{EscapeMsBuildXml(assemblyName)}</AssemblyName>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, repoRoot, WebBaseEngineProjects, feat);
        AppendUserProjectReferences(sb, userProjectRefs);
        sb.AppendLine("  </ItemGroup>");
        AppendSourceIncludes(sb, codeDir, sourceFiles);
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static void AppendEngineReferences(
        StringBuilder sb,
        string repoRoot,
        string[] baseProjects,
        PublishFeatures features)
    {
        foreach (var proj in baseProjects)
            AppendProjectRef(sb, repoRoot, proj);
        if (features.Audio)
            AppendProjectRef(sb, repoRoot, "Icicle.Audio");
        if (features.Physics)
        {
            AppendProjectRef(sb, repoRoot, "Icicle.Physics");
            AppendProjectRef(sb, repoRoot, "Icicle.Physics.Jolt");
        }
        if (features.Ui)
            AppendProjectRef(sb, repoRoot, "Icicle.UI");
        else if (features.Fonts)
            AppendProjectRef(sb, repoRoot, "Icicle.Text.Fonts");
        if (features.Importers)
            AppendProjectRef(sb, repoRoot, "Icicle.Importers");

        var genPath = Path.Combine(repoRoot, "Src", "Icicle.Generators", "Icicle.Generators.csproj");
        sb.AppendLine($"    <ProjectReference Include=\"{EscapeMsBuildXml(genPath)}\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" GlobalPropertiesToRemove=\"PublishAot;PublishReadyToRun;PublishTrimmed;PublishSingleFile;RunAOTCompilation;WasmEnableThreads;SelfContained;RuntimeIdentifier;TargetFramework\" />");
    }

    private static void AppendUserProjectReferences(StringBuilder sb, IReadOnlyList<string>? userProjectRefs)
    {
        if (userProjectRefs is null) return;
        foreach (var path in userProjectRefs)
            sb.AppendLine($"    <ProjectReference Include=\"{EscapeMsBuildXml(path)}\" />");
    }

    private static void AppendProjectRef(StringBuilder sb, string repoRoot, string proj)
    {
        var path = Path.Combine(repoRoot, "Src", proj, $"{proj}.csproj");
        sb.AppendLine($"    <ProjectReference Include=\"{EscapeMsBuildXml(path)}\" />");
    }

    /// <summary>Generates the browser WebAssembly boot class exported via <c>[JSExport]</c>.</summary>
    public static string GenerateWebProgram(
        string gameExpr,
        string assetsDir = "assets",
        string codeDir = "src",
        string? startSceneRel = null,
        bool includeImporters = false,
        PublishFeatures? features = null)
    {
        var feat = features ?? PublishFeatures.All(includeImporters);
        if (includeImporters && !feat.Importers)
            feat = feat with { Importers = true };

        var usings = new StringBuilder();
        if (feat.Audio) usings.Append("using Icicle.Audio;\n");
        if (feat.Importers) usings.Append("using Icicle.Importers;\n");
        if (feat.Physics) usings.Append("using Icicle.Physics;\nusing Icicle.Physics.Jolt;\n");
        if (feat.Fonts && !feat.Ui) usings.Append("using Icicle.Text.Fonts;\n");
        if (feat.Ui) usings.Append("using Icicle.UI;\n");

        var pluginLines = new StringBuilder();
        pluginLines.Append("                    RenderPlugins.Default,\n");
        if (feat.Audio) pluginLines.Append("                    AudioPlugin.Instance,\n");
        if (feat.Physics)
        {
            pluginLines.Append("                    PhysicsPlugin.Instance,\n");
            pluginLines.Append("                    JoltPhysicsPlugin.Instance,\n");
        }
        if (feat.Ui) pluginLines.Append("                    UiPlugin.Plugin,\n");
        if (feat.Importers) pluginLines.Append("                    ImportersPlugin.Instance,\n");

        var includeText = feat.Ui || feat.Fonts;
        var includeJolt = feat.Physics;
        var textUsing = includeText ? "using Icicle.Text;\n" : string.Empty;
        var paramList = new List<string>(4) { "string bridgeUrl" };
        if (includeText) paramList.Add("string textWasmUrl");
        if (includeJolt) paramList.Add("string joltWasmUrl");
        paramList.Add("string rootUrl");
        var bootParams = string.Join(", ", paramList);
        var textInit = includeText
            ? "        var textBackend = await BrowserTextBackend.LoadAsync(bridge, textWasmUrl).ConfigureAwait(false);\n        TextEngine.RegisterDefaultBackendFactory(() => Task.FromResult<ITextRasterBackend>(textBackend));\n"
            : string.Empty;
        var joltInit = includeJolt
            ? "        var joltBridge = await BrowserJoltBridge.LoadAsync(bridgeUrl, joltWasmUrl).ConfigureAwait(false);\n        JoltPhysicsBackend.RegisterDefaultBridge(joltBridge);\n"
            : string.Empty;
        var fontReg = feat.Fonts && !feat.Ui ? "        BuiltInFonts.Register();\n" : string.Empty;
        var assetsLit = ToSafeStringLiteral(assetsDir);
        var codeLit = ToSafeStringLiteral(codeDir);
        var sceneLit = startSceneRel is null ? "null" : ToSafeStringLiteral(startSceneRel);
        return $$"""
            using System.Runtime.InteropServices.JavaScript;
            using System.Runtime.Versioning;
            using System.Text;
            {{usings}}using Icicle.Core;
            using Icicle.Core.Protocol;
            using Icicle.Host.Browser;
            using Icicle.Render.Extract;
            {{textUsing}}
            namespace Icicle.Published.Web;

            public static class Program
            {
                public static void Main(string[] args) { }
            }

            [SupportedOSPlatform("browser")]
            public static partial class WebBoot
            {
                private static BrowserAppHost? s_host;

                [JSExport]
                public static async Task BootAsync({{bootParams}})
                {
                    var bridge = await BrowserInterop.CreateBridgeAsync(bridgeUrl).ConfigureAwait(false);
            {{textInit}}{{joltInit}}{{fontReg}}        var content = await BrowserContentAssets.LoadAsync(bridge, rootUrl).ConfigureAwait(false);
                    var game = {{gameExpr}};
                    var host = new BrowserAppHost(bridge);
                    s_host = host;

                    await host.MountAsync(new BrowserAppMountOptions(
                        "main",
                        (browserHost, mode, exec) => App.Create(new AppOptions(
                        [
                            InspectionPlugin.Instance,
                            StoragePlugin.Instance,
                            content.CreatePlugin({{assetsLit}}, {{codeLit}}),
            {{pluginLines}}                PluginRef.From(game),
                        ],
                        Host: new BrowserRenderHostAdapter(browserHost),
                        Mode: mode,
                        ExecutorMode: exec,
                        Profile: false)),
                        Mode: AppMode.Play,
                        ExecutorMode: ExecutorMode.Auto,
                        CanvasSelector: "#icicle-canvas",
                        Paused: false,
                        Inspect: false)).ConfigureAwait(false);

                    var startScene = (string?){{sceneLit}};
                    var app = host.TryGetApp("main");
                    if (app is not null && startScene is not null)
                    {
                        var bytes = await app.Assets.ReadFileAsync(startScene).ConfigureAwait(false);
                        var raw = await ProjectManifestCodec.ReadSceneRawAsync(
                            startScene,
                            () => Task.FromResult(Encoding.UTF8.GetString(bytes))).ConfigureAwait(false);
                        SceneCodec.LoadScene(app.World, raw, SceneLoadMode.Replace);
                    }
                }
            }
            """;
    }

    /// <summary>Generates the default full-viewport <c>index.html</c> for published Web bundles.</summary>
    public static string GenerateWebIndexHtml(string title) =>
        $$"""
        <!doctype html>
        <html lang="en">
          <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <title>{{EscapeHtml(title)}}</title>
            <link rel="icon" href="data:," />
            <style>
              html, body {
                margin: 0;
                width: 100%;
                height: 100%;
                overflow: hidden;
                background: #0d1015;
                color: #e6e9ef;
                font-family: system-ui, -apple-system, sans-serif;
              }
              #icicle-canvas {
                display: block;
                width: 100%;
                height: 100%;
              }
              #error {
                position: fixed;
                inset: 16px;
                margin: 0;
                padding: 12px 16px;
                max-width: 640px;
                height: fit-content;
                border-radius: 6px;
                border: 1px solid #bf616a;
                background: rgba(59, 29, 34, 0.94);
                color: #f8d7da;
                font-size: 14px;
                line-height: 1.5;
                white-space: pre-wrap;
              }
              #error[hidden] { display: none; }
            </style>
            <script type="importmap"></script>
          </head>
          <body>
            <canvas id="icicle-canvas"></canvas>
            <p id="error" role="alert" hidden></p>
            <script type="module" src="./main.js"></script>
          </body>
        </html>
        """;

    private static (string UrlLines, string BootCall) BuildWebBootLines(bool includeTextWasm, bool includeJoltWasm)
    {
        var urls = new StringBuilder();
        var args = new List<string>(4) { "bridgeUrl" };
        if (includeTextWasm)
        {
            urls.Append("  const textWasmUrl = new URL('./icicle-text.wasm', import.meta.url).href;\n");
            args.Add("textWasmUrl");
        }
        if (includeJoltWasm)
        {
            urls.Append("  const joltWasmUrl = new URL('./icicle-jolt.wasm', import.meta.url).href;\n");
            args.Add("joltWasmUrl");
        }
        args.Add("rootUrl");
        return (urls.ToString(), $"await exports.Icicle.Published.Web.WebBoot.BootAsync({string.Join(", ", args)});");
    }

    /// <summary>Generates the default ES module bootstrap script for published Web bundles.</summary>
    public static string GenerateWebMainJs(bool includeTextWasm = true, bool threads = false, bool includeJoltWasm = false)
    {
        if (threads)
        {
            return """
                const errorBox = document.querySelector('#error');
                const showError = (message) => {
                  if (!(errorBox instanceof HTMLElement)) return;
                  errorBox.hidden = false;
                  errorBox.textContent = message;
                };

                try {
                  if (!globalThis.crossOriginIsolated) {
                    throw new Error('Threaded Web builds require Cross-Origin-Opener-Policy: same-origin and Cross-Origin-Embedder-Policy: require-corp headers.');
                  }
                  const canvas = document.querySelector('#icicle-canvas');
                  if (!(canvas instanceof HTMLCanvasElement)) {
                    throw new Error('Canvas "#icicle-canvas" was not found.');
                  }
                  if (typeof canvas.transferControlToOffscreen !== 'function') {
                    throw new Error('OffscreenCanvas transferControlToOffscreen is not supported by this browser.');
                  }
                  if (canvas.getAttribute('tabindex') === null) {
                    canvas.setAttribute('tabindex', '0');
                  }

                  const initRect = canvas.getBoundingClientRect();
                  const dpr = globalThis.devicePixelRatio || 1;
                  const shownWidth = initRect.width || canvas.clientWidth || globalThis.innerWidth || 1;
                  const shownHeight = initRect.height || canvas.clientHeight || globalThis.innerHeight || 1;
                  const width = Math.max(1, Math.round(shownWidth * dpr));
                  const height = Math.max(1, Math.round(shownHeight * dpr));
                  canvas.width = width;
                  canvas.height = height;
                  const offscreen = canvas.transferControlToOffscreen();

                  const worker = new Worker(new URL('./worker.js', import.meta.url), { type: 'module' });
                  worker.addEventListener('message', (ev) => {
                    const data = ev.data;
                    if (data && data.type === 'icicle:error') {
                      showError(data.message || 'Worker boot failed.');
                      console.error('[icicle] web worker failed:', data.message);
                    }
                  });
                  worker.addEventListener('error', (ev) => {
                    showError(ev.message || 'Worker failed to start.');
                    console.error('[icicle] web worker error:', ev);
                  });
                  worker.addEventListener('messageerror', () => {
                    showError('Failed to deserialize message from worker.');
                  });

                  // Workers do not inherit the document importmap, so resolve fingerprinted dotnet.js here.
                  const dotnetUrl = typeof import.meta.resolve === 'function'
                    ? import.meta.resolve('./_framework/dotnet.js')
                    : new URL('./_framework/dotnet.js', import.meta.url).href;
                  worker.postMessage(
                    { type: 'icicle:offscreen-canvas', windowId: 'main', canvas: offscreen, width, height, shownWidth, shownHeight, dpr, dotnetUrl },
                    [offscreen],
                  );

                  const sendResize = (sw, sh) => {
                    const nextDpr = globalThis.devicePixelRatio || 1;
                    const nextSw = sw || canvas.clientWidth || 0;
                    const nextSh = sh || canvas.clientHeight || 0;
                    if (nextSw <= 0 || nextSh <= 0) return;
                    worker.postMessage({
                      type: 'icicle:offscreen-canvas',
                      windowId: 'main',
                      resize: true,
                      width: Math.max(1, Math.round(nextSw * nextDpr)),
                      height: Math.max(1, Math.round(nextSh * nextDpr)),
                      shownWidth: nextSw,
                      shownHeight: nextSh,
                      dpr: nextDpr,
                    });
                  };
                  if (typeof ResizeObserver === 'function') {
                    new ResizeObserver((entries) => {
                      const box = entries[0]?.contentRect;
                      if (box) sendResize(box.width, box.height);
                    }).observe(canvas);
                  }
                  globalThis.addEventListener('resize', () => {
                    const r = canvas.getBoundingClientRect();
                    sendResize(r.width, r.height);
                  }, { passive: true });

                  const forwardPointer = (type) => (e) => {
                    if (type === 'pointerdown') {
                      canvas.focus({ preventScroll: true });
                      try { canvas.setPointerCapture(e.pointerId); } catch {}
                    }
                    const r = canvas.getBoundingClientRect();
                    worker.postMessage({
                      type: 'icicle:input',
                      windowId: 'main',
                      event: {
                        type,
                        pointerId: e.pointerId,
                        clientX: e.clientX - r.left,
                        clientY: e.clientY - r.top,
                        button: e.button,
                        buttons: e.buttons,
                        movementX: e.movementX,
                        movementY: e.movementY,
                        shiftKey: e.shiftKey,
                        ctrlKey: e.ctrlKey,
                        altKey: e.altKey,
                        metaKey: e.metaKey,
                      },
                    });
                  };
                  for (const type of ['pointerdown', 'pointermove', 'pointerup', 'pointercancel']) {
                    canvas.addEventListener(type, forwardPointer(type));
                  }
                  canvas.addEventListener('wheel', (e) => {
                    const r = canvas.getBoundingClientRect();
                    worker.postMessage({
                      type: 'icicle:input',
                      windowId: 'main',
                      event: {
                        type: 'wheel',
                        clientX: e.clientX - r.left,
                        clientY: e.clientY - r.top,
                        deltaX: e.deltaX,
                        deltaY: e.deltaY,
                        deltaMode: e.deltaMode,
                        shiftKey: e.shiftKey,
                        ctrlKey: e.ctrlKey,
                        altKey: e.altKey,
                        metaKey: e.metaKey,
                      },
                    });
                  }, { passive: true });
                  const forwardKey = (type) => (e) => {
                    worker.postMessage({
                      type: 'icicle:input',
                      windowId: 'main',
                      event: {
                        type,
                        code: e.code,
                        key: e.key,
                        repeat: e.repeat,
                        isComposing: e.isComposing,
                        keyCode: e.keyCode,
                        shiftKey: e.shiftKey,
                        ctrlKey: e.ctrlKey,
                        altKey: e.altKey,
                        metaKey: e.metaKey,
                      },
                    });
                  };
                  canvas.addEventListener('keydown', forwardKey('keydown'));
                  canvas.addEventListener('keyup', forwardKey('keyup'));
                  globalThis.addEventListener('blur', () => {
                    worker.postMessage({ type: 'icicle:input', windowId: 'main', event: { type: 'blur' } });
                  });
                } catch (err) {
                  const message = err instanceof Error ? `${err.name}: ${err.message}` : String(err);
                  showError(message);
                  console.error('[icicle] web boot failed:', err);
                }
                """;
        }

        var (urlLines, bootCall) = BuildWebBootLines(includeTextWasm, includeJoltWasm);
        return $$"""
            import { dotnet } from './_framework/dotnet.js';

            const errorBox = document.querySelector('#error');
            const showError = (message) => {
              if (!(errorBox instanceof HTMLElement)) return;
              errorBox.hidden = false;
              errorBox.textContent = message;
            };

            try {
              const { getAssemblyExports, getConfig } = await dotnet.create();
              const config = getConfig();
              const exports = await getAssemblyExports(config.mainAssemblyName);
              const rootUrl = new URL('./', import.meta.url).href;
              const bridgeUrl = new URL('./icicle-browser.js', import.meta.url).href;
            {{urlLines}}  {{bootCall}}
            } catch (err) {
              const message = err instanceof Error ? `${err.name}: ${err.message}` : String(err);
              showError(message);
              console.error('[icicle] web boot failed:', err);
            }
            """;
    }

    /// <summary>Generates the Dedicated Worker ES module entry point for threaded Web bundles.</summary>
    public static string GenerateWebWorkerJs(bool includeTextWasm = true, bool includeJoltWasm = false)
    {
        var (urlLines, bootCall) = BuildWebBootLines(includeTextWasm, includeJoltWasm);
        return $$"""
            import { attachWorkerCanvasHost, registerOffscreenCanvas } from './icicle-browser.js';

            const reportError = (err) => {
              const message = err instanceof Error ? `${err.name}: ${err.message}` : String(err);
              self.postMessage({ type: 'icicle:error', message });
              console.error('[icicle] web worker boot failed:', err);
            };

            self.addEventListener('unhandledrejection', (ev) => reportError(ev.reason));
            attachWorkerCanvasHost('main');

            const waitForCanvas = () => new Promise((resolve) => {
              const onInit = (ev) => {
                const data = ev?.data;
                if (!data || data.type !== 'icicle:offscreen-canvas' || !data.canvas) return;
                self.removeEventListener('message', onInit);
                resolve(data);
              };
              self.addEventListener('message', onInit);
            });

            try {
              const init = await waitForCanvas();
              registerOffscreenCanvas(String(init.windowId || 'main'), init.canvas, init);
              self.postMessage({ type: 'icicle:status', status: 'booting' });

              // Marks this Dedicated Worker as the Mono runtime host instead of a spawned pthread worker.
              globalThis.dotnetSidecar = true;
              const rawDotnetUrl = init.dotnetUrl || new URL('./_framework/dotnet.js', import.meta.url).href;
              const resolvedDotnet = new URL(rawDotnetUrl, self.location.href);
              if (resolvedDotnet.origin !== self.location.origin || resolvedDotnet.origin === 'null') {
                throw new Error('Refusing cross-origin dotnetUrl.');
              }
              const dotnetUrl = resolvedDotnet.href;
              const { dotnet } = await import(dotnetUrl);
              const poolSize = Math.min(28, Math.max(16, Math.min(globalThis.navigator?.hardwareConcurrency || 4, 10) + 14));
              // Work around .NET 11 dotnet.native.js capturing ENVIRONMENT_IS_WORKER before initializeReplacements,
              // and pre-size the pthread pool for Mono runtime threads plus ParallelExecutor workers.
              const savedWgs = globalThis.WorkerGlobalScope;
              let runtime;
              try {
                if (savedWgs !== undefined) globalThis.WorkerGlobalScope = undefined;
                runtime = await dotnet
                  .withConfig({
                    jsThreadBlockingMode: 'DangerousAllowBlockingWait',
                    pthreadPoolInitialSize: poolSize,
                    pthreadPoolUnusedSize: 6,
                  })
                  .create();
              } finally {
                if (savedWgs !== undefined) globalThis.WorkerGlobalScope = savedWgs;
              }
              const { getAssemblyExports, getConfig } = runtime;
              const config = getConfig();
              const exports = await getAssemblyExports(config.mainAssemblyName);
              const rootUrl = new URL('./', import.meta.url).href;
              const bridgeUrl = new URL('./icicle-browser.js', import.meta.url).href;
            {{urlLines}}  {{bootCall}}
              self.postMessage({ type: 'icicle:ready' });
            } catch (err) {
              reportError(err);
            }
            """;
    }

    /// <summary>Publishes a Project as a standalone Desktop or static Web bundle, cleaning temporary directories in all paths.</summary>
    public static Task<PublishProjectResult> PublishProjectAsync(
        PublishProjectOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrEmpty(options.Name))
            ValidateBundleName(options.Name);

        return options.Target == PublishTarget.Web
            ? PublishWebAsync(options, cancellationToken)
            : PublishDesktopAsync(options, cancellationToken);
    }

    private static async Task<PublishProjectResult> PublishDesktopAsync(
        PublishProjectOptions options,
        CancellationToken ct)
    {
        var profile = options.Profile;
        if (profile == PublishProfile.Aot && (options.NoJit || !string.IsNullOrWhiteSpace(options.PublicKeyPem)))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                "--no-jit and --pub-key are only valid with --profile split.");
        }
        if (profile == PublishProfile.Split && !options.Bake)
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                "Desktop split publishing requires packaged content (omit --no-bake).");
        }
        if (!string.IsNullOrWhiteSpace(options.PublicKeyPem) && !PatchSignature.IsValidPublicKeyPem(options.PublicKeyPem))
        {
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                "Invalid ECDSA NIST P-256 public key PEM.");
        }

        var repoRoot = options.RepoRoot ?? FindRepoRoot()
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate the Icicle engine source root (IcicleEngine.slnx).");
        var rid = string.IsNullOrEmpty(options.RuntimeIdentifier) ? ResolveCurrentRid() : options.RuntimeIdentifier;
        ValidateRuntimeIdentifier(rid);

        var runner = options.RunProcess ?? RunProcessAsync;
        var extraPlugins = options.ExtraPlugins ?? CliEnginePlugins.OfflineAssets;

        return await PublishStage.WithPublishTargetAsync(
            new PublishStageOptions(options.ProjectDir, options.OutDir, rid, options.Name, options.Bake, options.GamePlugin, extraPlugins),
            async stage =>
            {
                ValidateBundleName(stage.Name);
                var codeDir = Path.Combine(stage.ProjectDir, stage.Opened.Manifest.CodeDir);
                var entryRel = await stage.Opened.GetGamePathAsync().ConfigureAwait(false);
                var entryFull = Path.GetFullPath(Path.Combine(stage.ProjectDir, entryRel));
                if (!File.Exists(entryFull))
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Game entry \"{entryRel}\" does not exist.");

                var sources = CollectCSharpSources(codeDir);
                var userRefs = DiscoverUserProjectReferences(stage.ProjectDir, repoRoot);
                var allScanSources = CollectScanSources(sources, userRefs);
                var assetsDir = Path.Combine(stage.ProjectDir, stage.Opened.Manifest.AssetsDir);
                var features = DetectFeatures(allScanSources, assetsDir, includeImporters: !stage.ShouldBake, includeFonts: options.IncludeFonts);

                var (nativeLibs, missingLibs) = FindNativeLibraries(repoRoot, options.NativeBuildDir, includePhysics: features.Physics);
                if (missingLibs.Count > 0)
                {
                    throw new IcicleError(
                        IcicleErrorCodes.BadState,
                        $"Missing required native shared library \"{missingLibs[0]}\".",
                        hint: "Build native libraries into IcicleEngine/Native/Build/ or set ICICLE_WGPU_NATIVE_LIB, ICICLE_DESKTOP_ADDON, ICICLE_TEXT_LIB, and ICICLE_JOLT_LIB.");
                }

                if (Directory.Exists(stage.OutputDir))
                    Directory.Delete(stage.OutputDir, recursive: true);
                Directory.CreateDirectory(stage.OutputDir);

                var bakedAssets = 0;
                long? buildTimestamp = null;
                var engineVersion = string.IsNullOrWhiteSpace(options.EngineVersion)
                    ? CliApp.VersionString()
                    : options.EngineVersion;

                var tempDir = CreateTempStagingDir();
                try
                {
                    var exeName = rid.StartsWith("win", StringComparison.OrdinalIgnoreCase)
                        ? $"{stage.Name}.exe"
                        : stage.Name;
                    var destExe = Path.Combine(stage.OutputDir, exeName);

                    if (profile == PublishProfile.Split)
                    {
                        var (assemblyBytes, gameEntry) = await BuildCustomerAssembliesAsync(
                            stage.Name,
                            stage.ProjectDir,
                            repoRoot,
                            codeDir,
                            sources,
                            entryFull,
                            features,
                            userRefs,
                            runner,
                            ct).ConfigureAwait(false);

                        var bakeRes = await stage.BakeIntoAsync(
                            stage.OutputDir,
                            ct,
                            buildTimestamp: options.BuildTimestamp,
                            assemblies: assemblyBytes,
                            gameEntry: gameEntry).ConfigureAwait(false);
                        bakedAssets = bakeRes.Assets;
                        buildTimestamp = bakeRes.BuildTimestamp;
                        File.Copy(
                            Path.Combine(stage.ProjectDir, ProjectManifestCodec.FileName),
                            Path.Combine(stage.OutputDir, ProjectManifestCodec.FileName),
                            overwrite: true);

                        var noJit = options.NoJit || IsNoJitRid(rid);
                        var pinnedBaseHash = string.IsNullOrWhiteSpace(options.PublicKeyPem) ? null : bakeRes.HeaderSha256;
                        var hostCsprojPath = Path.Combine(tempDir, $"{stage.Name}.csproj");
                        var hostProgramPath = Path.Combine(tempDir, "Program.cs");
                        var publishOut = Path.Combine(tempDir, "out");

                        await File.WriteAllTextAsync(
                            hostCsprojPath,
                            GenerateDesktopSplitHostCsproj(stage.Name, repoRoot, noJit, features),
                            Utf8NoBom,
                            ct).ConfigureAwait(false);
                        await File.WriteAllTextAsync(
                            hostProgramPath,
                            GenerateDesktopSplitProgram(stage.Name, engineVersion, options.PublicKeyPem, noJit, features, pinnedBaseHash),
                            Utf8NoBom,
                            ct).ConfigureAwait(false);

                        var artifactsDir = PublishCacheDir(stage.ProjectDir, "desktop", profile);
                        var pubArgs = new List<string>
                        {
                            "publish",
                            hostCsprojPath,
                            "-c", "Release",
                            "-r", rid,
                            "-p:IcicleExcludeRoslyn=true",
                            "-p:UseArtifactsOutput=true",
                            $"-p:ArtifactsPath={EscapeMsBuild(artifactsDir)}",
                            "-o", publishOut,
                        };
                        var proc = await runner("dotnet", pubArgs, tempDir, ct).ConfigureAwait(false);
                        if (proc.ExitCode != 0)
                            throw new IcicleError("icicle.build_failed", $"Failed to publish desktop split host: {FormatProcessFailure(proc)}");

                        var builtExe = Path.Combine(publishOut, exeName);
                        if (!File.Exists(builtExe))
                            throw new IcicleError("icicle.build_failed", $"Expected published executable \"{exeName}\" was not produced.");

                        CopyDirectoryRecursive(publishOut, stage.OutputDir, ct, excludePdb: true);
                        if (!OperatingSystem.IsWindows())
                            SetExecutableBit(destExe);
                    }
                    else
                    {
                        if (stage.ShouldBake)
                        {
                            var bakeRes = await stage.BakeIntoAsync(stage.OutputDir, ct, buildTimestamp: options.BuildTimestamp).ConfigureAwait(false);
                            bakedAssets = bakeRes.Assets;
                            buildTimestamp = bakeRes.BuildTimestamp;
                            File.Copy(
                                Path.Combine(stage.ProjectDir, ProjectManifestCodec.FileName),
                                Path.Combine(stage.OutputDir, ProjectManifestCodec.FileName),
                                overwrite: true);
                        }
                        else
                        {
                            CopyUnbakedProject(stage.ProjectDir, stage.OutputDir, ct);
                        }

                        var gameExpr = DiscoverGameEntryExpression(sources, entryFull);
                        var csprojPath = Path.Combine(tempDir, $"{stage.Name}.csproj");
                        var programPath = Path.Combine(tempDir, "Program.cs");
                        var publishOut = Path.Combine(tempDir, "out");

                        await File.WriteAllTextAsync(
                            csprojPath,
                            GenerateDesktopCsproj(stage.Name, repoRoot, codeDir, sources, includeImporters: !stage.ShouldBake, features, userRefs),
                            Utf8NoBom,
                            ct).ConfigureAwait(false);
                        await File.WriteAllTextAsync(
                            programPath,
                            GenerateDesktopProgram(gameExpr, stage.Name, includeImporters: !stage.ShouldBake, features, engineVersion),
                            Utf8NoBom,
                            ct).ConfigureAwait(false);

                        var artifactsDir = PublishCacheDir(stage.ProjectDir, "desktop", profile);
                        var pubArgs = new List<string>
                        {
                            "publish",
                            csprojPath,
                            "-c", "Release",
                            "-r", rid,
                            "-p:IcicleExcludeRoslyn=true",
                            "-p:UseArtifactsOutput=true",
                            $"-p:ArtifactsPath={EscapeMsBuild(artifactsDir)}",
                            "-o", publishOut,
                        };
                        var proc = await runner("dotnet", pubArgs, tempDir, ct).ConfigureAwait(false);
                        if (proc.ExitCode != 0)
                            throw new IcicleError("icicle.build_failed", $"Failed to publish desktop executable: {FormatProcessFailure(proc)}");

                        var builtExe = Path.Combine(publishOut, exeName);
                        if (!File.Exists(builtExe))
                            throw new IcicleError("icicle.build_failed", $"Expected published executable \"{exeName}\" was not produced.");

                        File.Copy(builtExe, destExe, overwrite: true);
                        if (!OperatingSystem.IsWindows())
                            SetExecutableBit(destExe);
                    }

                    foreach (var lib in nativeLibs)
                        File.Copy(lib.SourcePath, Path.Combine(stage.OutputDir, lib.FileName), overwrite: true);

                    var licenses = FindLicenseFiles(repoRoot, includePhysics: features.Physics);
                    if (licenses.Count > 0)
                    {
                        var licDir = Path.Combine(stage.OutputDir, "LICENSES");
                        Directory.CreateDirectory(licDir);
                        foreach (var lic in licenses)
                            File.Copy(lic.SourcePath, Path.Combine(licDir, lic.FileName), overwrite: true);
                    }

                    var profileSlug = profile == PublishProfile.Split ? "split" : "aot";
                    return new PublishProjectResult(PublishTarget.Desktop, stage.OutputDir, destExe, bakedAssets, profileSlug, buildTimestamp);
                }
                finally
                {
                    SafeDeleteDirectory(tempDir);
                }
            },
            ct).ConfigureAwait(false);
    }

    internal static async Task<(Dictionary<string, byte[]> Assemblies, ContentGameEntry GameEntry)> BuildCustomerAssembliesAsync(
        string bundleName,
        string projectDir,
        string repoRoot,
        string codeDir,
        IReadOnlyList<string> sources,
        string entryFull,
        PublishFeatures features,
        IReadOnlyList<string> userProjectRefs,
        PublishProcessRunner runner,
        CancellationToken ct)
    {
        var (reflectionType, member, _) = RoslynGameLoader.DiscoverEntryTarget(sources, entryFull);
        var entryAsmFile = $"{bundleName}.Game.dll";
        if (!AssetManifest.IsSafeAssemblyName(entryAsmFile))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Invalid split game assembly name \"{entryAsmFile}\".");

        var tempDir = CreateTempStagingDir();
        try
        {
            var gameCsprojPath = Path.Combine(tempDir, $"{bundleName}.Game.csproj");
            var gameOut = Path.Combine(tempDir, "game-out");
            await File.WriteAllTextAsync(
                gameCsprojPath,
                GenerateDesktopSplitGameCsproj(bundleName, repoRoot, codeDir, sources, features, userProjectRefs),
                Utf8NoBom,
                ct).ConfigureAwait(false);

            var cacheDir = PublishCacheDir(projectDir, "desktop-game", PublishProfile.Split);
            var buildArgs = new List<string>
            {
                "build",
                gameCsprojPath,
                "-c", "Release",
                "-p:IcicleExcludeRoslyn=true",
                "-p:UseArtifactsOutput=true",
                $"-p:ArtifactsPath={EscapeMsBuild(cacheDir)}",
                "-o", gameOut,
            };
            var proc = await runner("dotnet", buildArgs, tempDir, ct).ConfigureAwait(false);
            if (proc.ExitCode != 0)
                throw new IcicleError("icicle.build_failed", $"Failed to build customer game assemblies: {FormatProcessFailure(proc)}");

            if (!Directory.Exists(gameOut))
                throw new IcicleError("icicle.build_failed", "Expected customer assembly output directory was not produced.");

            var assemblies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var dlls = new DirectoryInfo(gameOut)
                .EnumerateFiles("*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(static f => f.Name, StringComparer.Ordinal);

            foreach (var dll in dlls)
            {
                ct.ThrowIfCancellationRequested();
                if (dll.LinkTarget is not null || (dll.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Customer assembly \"{dll.Name}\" must not be a symbolic link.");
                var fileName = dll.Name;
                var isEntry = string.Equals(fileName, entryAsmFile, StringComparison.OrdinalIgnoreCase);
                if (!isEntry && EngineAssemblyNames.Contains(fileName))
                    continue;
                if (!AssetManifest.IsSafeAssemblyName(fileName))
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Unsafe customer assembly name \"{fileName}\".");

                var bytes = await File.ReadAllBytesAsync(dll.FullName, ct).ConfigureAwait(false);
                if (!PureIlInspector.IsPureIl(bytes, out var reason))
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Customer assembly \"{fileName}\" is not pure IL: {reason}");

                assemblies[isEntry ? entryAsmFile : fileName] = bytes;
            }

            if (!assemblies.ContainsKey(entryAsmFile))
                throw new IcicleError("icicle.build_failed", $"Expected customer entry assembly \"{entryAsmFile}\" was not produced.");

            return (assemblies, new ContentGameEntry(entryAsmFile, reflectionType, member));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    internal static IReadOnlyList<string> CollectScanSources(IReadOnlyList<string> sources, IReadOnlyList<string> userProjectRefs)
    {
        if (userProjectRefs.Count == 0)
            return sources;
        var all = new List<string>(sources);
        foreach (var projPath in userProjectRefs)
        {
            var dir = Path.GetDirectoryName(projPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                all.AddRange(CollectCSharpSources(dir));
        }
        return all;
    }

    internal static PublishProcessRunner DefaultProcessRunner => RunProcessAsync;

    private static async Task<PublishProjectResult> PublishWebAsync(
        PublishProjectOptions options,
        CancellationToken ct)
    {
        var profile = options.Profile;
        if (profile != PublishProfile.Aot)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "Web publishing only supports full AOT mode (--profile aot).");
        if (options.NoJit || !string.IsNullOrWhiteSpace(options.PublicKeyPem))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "--no-jit and --pub-key are only valid for desktop split bundles.");

        var repoRoot = options.RepoRoot ?? FindRepoRoot()
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate the Icicle engine source root (IcicleEngine.slnx).");

        var browserJs = FindWebAsset(repoRoot,
            Path.Combine("Src", "Icicle.WebRunner", "wwwroot", "icicle-browser.js"),
            Path.Combine("Src", "Icicle.Host.Browser", "wwwroot", "icicle-browser.js"))
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate icicle-browser.js in the repository.");

        var runner = options.RunProcess ?? RunProcessAsync;
        var extraPlugins = options.ExtraPlugins ?? CliEnginePlugins.OfflineAssets;

        return await PublishStage.WithPublishTargetAsync(
            new PublishStageOptions(options.ProjectDir, options.OutDir, "web", options.Name, options.Bake, options.GamePlugin, extraPlugins),
            async stage =>
            {
                ValidateBundleName(stage.Name);
                var codeDir = Path.Combine(stage.ProjectDir, stage.Opened.Manifest.CodeDir);
                var entryRel = await stage.Opened.GetGamePathAsync().ConfigureAwait(false);
                var entryFull = Path.GetFullPath(Path.Combine(stage.ProjectDir, entryRel));
                if (!File.Exists(entryFull))
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Game entry \"{entryRel}\" does not exist.");

                var sources = CollectCSharpSources(codeDir);
                var gameExpr = DiscoverGameEntryExpression(sources, entryFull);
                var startScene = await stage.Opened.GetStartScenePathAsync().ConfigureAwait(false);

                if (!stage.ShouldBake)
                {
                    throw new IcicleError(
                        IcicleErrorCodes.InvalidInput,
                        "Web publishing requires packaged content (omit --no-bake).");
                }

                if (Directory.Exists(stage.OutputDir))
                    Directory.Delete(stage.OutputDir, recursive: true);
                Directory.CreateDirectory(stage.OutputDir);

                var tempDir = CreateTempStagingDir();
                try
                {
                    var csprojPath = Path.Combine(tempDir, $"{stage.Name}.csproj");
                    var programPath = Path.Combine(tempDir, "Program.cs");
                    var wwwroot = Path.Combine(tempDir, "wwwroot");
                    var publishOut = Path.Combine(tempDir, "out");
                    Directory.CreateDirectory(wwwroot);

                    var customIndex = Path.Combine(stage.ProjectDir, "index.html");
                    if (File.Exists(customIndex))
                    {
                        File.Copy(customIndex, Path.Combine(wwwroot, "index.html"), overwrite: true);
                    }
                    else
                    {
                        await File.WriteAllTextAsync(
                            Path.Combine(wwwroot, "index.html"),
                            GenerateWebIndexHtml(stage.Name),
                            Utf8NoBom,
                            ct).ConfigureAwait(false);
                    }

                    var userRefs = DiscoverUserProjectReferences(stage.ProjectDir, repoRoot);
                    var allScanSources = CollectScanSources(sources, userRefs);
                    var assetsDir = Path.Combine(stage.ProjectDir, stage.Opened.Manifest.AssetsDir);
                    var features = DetectFeatures(allScanSources, assetsDir, includeImporters: !stage.ShouldBake, includeFonts: options.IncludeFonts);
                    var includeText = features.Ui || features.Fonts;
                    var includeJolt = features.Physics;

                    await File.WriteAllTextAsync(
                        Path.Combine(wwwroot, "main.js"),
                        GenerateWebMainJs(includeText, options.Threads, includeJolt),
                        Utf8NoBom,
                        ct).ConfigureAwait(false);
                    if (options.Threads)
                    {
                        await File.WriteAllTextAsync(
                            Path.Combine(wwwroot, "worker.js"),
                            GenerateWebWorkerJs(includeText, includeJolt),
                            Utf8NoBom,
                            ct).ConfigureAwait(false);
                    }
                    File.Copy(browserJs, Path.Combine(wwwroot, "icicle-browser.js"), overwrite: true);
                    if (includeText)
                    {
                        var textWasm = FindWebAsset(repoRoot,
                            Path.Combine("Native", "Wasm", "icicle-text.wasm"),
                            Path.Combine("Src", "Icicle.WebRunner", "wwwroot", "icicle-text.wasm"))
                            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate Native/Wasm/icicle-text.wasm in the repository.");
                        File.Copy(textWasm, Path.Combine(wwwroot, "icicle-text.wasm"), overwrite: true);
                    }
                    if (includeJolt)
                    {
                        var joltWasm = FindWebAsset(repoRoot,
                            Path.Combine("Native", "Wasm", "icicle-jolt.wasm"),
                            Path.Combine("Src", "Icicle.WebRunner", "wwwroot", "icicle-jolt.wasm"))
                            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate Native/Wasm/icicle-jolt.wasm in the repository.");
                        File.Copy(joltWasm, Path.Combine(wwwroot, "icicle-jolt.wasm"), overwrite: true);
                    }

                    await File.WriteAllTextAsync(
                        csprojPath,
                        GenerateWebCsproj(stage.Name, repoRoot, codeDir, sources, includeImporters: !stage.ShouldBake, profile, options.Threads, features, userRefs),
                        Utf8NoBom,
                        ct).ConfigureAwait(false);
                    await File.WriteAllTextAsync(
                        programPath,
                        GenerateWebProgram(gameExpr, stage.Opened.Manifest.AssetsDir, stage.Opened.Manifest.CodeDir, startScene, includeImporters: !stage.ShouldBake, features),
                        Utf8NoBom,
                        ct).ConfigureAwait(false);

                    // Bake before calling dotnet publish so broken asset refs fail fast.
                    var bakeRes = await stage.BakeIntoAsync(
                        stage.OutputDir,
                        ct,
                        buildTimestamp: options.BuildTimestamp,
                        writePackIndex: true).ConfigureAwait(false);
                    var bakedAssets = bakeRes.Assets;

                    var artifactsDir = PublishCacheDir(stage.ProjectDir, options.Threads ? "web-mt" : "web", profile);
                    var pubArgs = new[]
                    {
                        "publish",
                        csprojPath,
                        "-c", "Release",
                        "-p:UseArtifactsOutput=true",
                        $"-p:ArtifactsPath={EscapeMsBuild(artifactsDir)}",
                        "-o", publishOut,
                    };
                    var proc = await runner("dotnet", pubArgs, tempDir, ct).ConfigureAwait(false);
                    if (proc.ExitCode != 0)
                    {
                        var detail = FormatProcessFailure(proc);
                        throw new IcicleError("icicle.build_failed", $"Failed to publish web bundle: {detail}");
                    }

                    CopyDirectoryRecursive(wwwroot, stage.OutputDir, ct);
                    var publishedWwwroot = Path.Combine(publishOut, "wwwroot");
                    if (Directory.Exists(publishedWwwroot))
                        CopyDirectoryRecursive(publishedWwwroot, stage.OutputDir, ct);
                    if (!includeText)
                    {
                        foreach (var file in new[] { "icicle-text.wasm", "icicle-text.wasm.br", "icicle-text.wasm.gz" })
                            File.Delete(Path.Combine(stage.OutputDir, file));
                    }
                    if (!includeJolt)
                    {
                        foreach (var file in new[] { "icicle-jolt.wasm", "icicle-jolt.wasm.br", "icicle-jolt.wasm.gz" })
                            File.Delete(Path.Combine(stage.OutputDir, file));
                    }
                    if (!options.Threads)
                    {
                        foreach (var file in new[] { "worker.js", "worker.js.br", "worker.js.gz" })
                            File.Delete(Path.Combine(stage.OutputDir, file));
                    }

                    File.Copy(
                        Path.Combine(stage.ProjectDir, ProjectManifestCodec.FileName),
                        Path.Combine(stage.OutputDir, ProjectManifestCodec.FileName),
                        overwrite: true);

                    var webLicDir = Path.Combine(repoRoot, "Native", "Text", "Licenses");
                    if (Directory.Exists(webLicDir))
                    {
                        var destLicDir = Path.Combine(stage.OutputDir, "LICENSES");
                        Directory.CreateDirectory(destLicDir);
                        foreach (var licPath in Directory.EnumerateFiles(webLicDir))
                            File.Copy(licPath, Path.Combine(destLicDir, Path.GetFileName(licPath)), overwrite: true);
                    }
                    if (includeJolt)
                    {
                        var joltLic = Path.Combine(repoRoot, "Native", "Jolt", "Licenses", "JoltPhysics-MIT.txt");
                        if (File.Exists(joltLic))
                        {
                            var destLicDir = Path.Combine(stage.OutputDir, "LICENSES");
                            Directory.CreateDirectory(destLicDir);
                            File.Copy(joltLic, Path.Combine(destLicDir, "JoltPhysics-MIT.txt"), overwrite: true);
                        }
                    }

                    var entryHtml = Path.Combine(stage.OutputDir, "index.html");
                    return new PublishProjectResult(PublishTarget.Web, stage.OutputDir, entryHtml, bakedAssets, BuildTimestamp: bakeRes.BuildTimestamp);
                }
                finally
                {
                    SafeDeleteDirectory(tempDir);
                }
            },
            ct).ConfigureAwait(false);
    }

    private static string? FindWebAsset(string repoRoot, params string[] relativeCandidates)
    {
        foreach (var rel in relativeCandidates)
        {
            var full = Path.Combine(repoRoot, rel);
            if (File.Exists(full))
                return full;
        }
        return null;
    }

    private static void AppendSourceIncludes(StringBuilder sb, string codeDir, IReadOnlyList<string> sourceFiles)
    {
        if (sourceFiles.Count == 0) return;
        sb.AppendLine("  <ItemGroup>");
        foreach (var file in sourceFiles)
        {
            var rel = Path.GetRelativePath(codeDir, file).Replace('\\', '/');
            sb.AppendLine($"    <Compile Include=\"{EscapeMsBuildXml(file)}\" Link=\"game/{EscapeMsBuildXml(rel)}\" />");
        }
        sb.AppendLine("  </ItemGroup>");
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeTokenRegex();

    internal static void ValidateBundleName(string name)
    {
        if (string.IsNullOrEmpty(name) ||
            name.Contains("..", StringComparison.Ordinal) ||
            !SafeTokenRegex().IsMatch(name))
        {
            throw Launch.UsageError($"Invalid bundle name \"{name}\".");
        }
    }

    private static void ValidateRuntimeIdentifier(string rid)
    {
        if (string.IsNullOrEmpty(rid) ||
            rid.Contains("..", StringComparison.Ordinal) ||
            !SafeTokenRegex().IsMatch(rid))
        {
            throw Launch.UsageError($"Invalid runtime identifier \"{rid}\".");
        }
    }

    private static void CopyUnbakedProject(string sourceRoot, string destRoot, CancellationToken ct)
    {
        foreach (var entry in new DirectoryInfo(sourceRoot).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (CopyExcluded.Contains(entry.Name)) continue;
            if (PublishStage.ContainsPath(entry.FullName, destRoot)) continue;
            var target = Path.Combine(destRoot, entry.Name);
            if (entry is DirectoryInfo)
                CopyDirectoryRecursive(entry.FullName, target, ct);
            else if (entry is FileInfo)
                File.Copy(entry.FullName, target, overwrite: true);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir, CancellationToken ct, bool excludePdb = false)
    {
        Directory.CreateDirectory(destDir);
        foreach (var entry in new DirectoryInfo(sourceDir).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var target = Path.Combine(destDir, entry.Name);
            if (entry is DirectoryInfo)
                CopyDirectoryRecursive(entry.FullName, target, ct, excludePdb);
            else if (entry is FileInfo && (!excludePdb || !entry.Name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)))
                File.Copy(entry.FullName, target, overwrite: true);
        }
    }

    private static string FormatProcessFailure(PublishProcessResult proc)
    {
        var err = proc.Stderr.Trim();
        var std = proc.Stdout.Trim();
        if (err.Length == 0) return std;
        if (std.Length == 0) return err;
        return $"{err}\n{std}";
    }

    private static string CreateTempStagingDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"icicle-pub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of staging directory.
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void SetExecutableBit(string path)
    {
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    private static async Task<PublishProcessResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)
            ?? throw new IcicleError("icicle.build_failed", $"Could not start \"{fileName}\".");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return new PublishProcessResult(proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    /// <summary>Percent-escapes MSBuild property, item, metadata, and list metacharacters.</summary>
    public static string EscapeMsBuild(string value) =>
        value.Replace("%", "%25", StringComparison.Ordinal)
            .Replace("$", "%24", StringComparison.Ordinal)
            .Replace("@", "%40", StringComparison.Ordinal)
            .Replace(";", "%3B", StringComparison.Ordinal)
            .Replace("(", "%28", StringComparison.Ordinal)
            .Replace(")", "%29", StringComparison.Ordinal);

    private static string EscapeXml(string value) => SecurityElement.Escape(value) ?? value;

    private static string EscapeMsBuildXml(string value) => EscapeXml(EscapeMsBuild(value));

    private static string ToSafeStringLiteral(string value) =>
        JsonUtil.ToCompactJson(JsonValue.Create(value))
            .Replace("\u0085", "\\u0085", StringComparison.Ordinal)
            .Replace("\u2028", "\\u2028", StringComparison.Ordinal)
            .Replace("\u2029", "\\u2029", StringComparison.Ordinal);

    private static string PublishCacheDir(string projectDir, string targetSlug, PublishProfile profile)
    {
        var profileSlug = profile == PublishProfile.Split ? "split" : "aot";
        var dir = Path.Combine(projectDir, ".icicle", "publish-cache", $"{targetSlug}-{profileSlug}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string EscapeHtml(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
}
