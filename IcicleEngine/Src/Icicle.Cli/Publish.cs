using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor;
using Icicle.Host.Native;
using Icicle.Native;
using Icicle.Net;
using Icicle.Physics.Jolt;
using Icicle.UI;

namespace Icicle.Cli;

public enum PublishTarget
{
    Desktop,
    Web,
    Android,
    Ios,
}

public enum PublishProfile
{
    Aot,
    Split,
}

/// <summary>What of the engine a published Game carries beside what every Game has.</summary>
/// <param name="Plugins">The ids of the Optional Plugins its Project turns on.</param>
/// <param name="Text">Whether it draws text without a Plugin that needs the fonts.</param>
/// <param name="Importers">Whether it ships loose assets, which it imports as it runs.</param>
public sealed record PublishFeatures(IReadOnlyCollection<string> Plugins, bool Text = false, bool Importers = false, bool DevConsole = false)
{
    public bool Has(string plugin) => Plugins.Contains(plugin);
    public bool Fonts => Text || DevConsole || Has(UiPlugin.PluginId);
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
    /// <summary>Optional positive 64-bit build timestamp stamped into <c>content/base-&lt;timestamp&gt;.icpak</c> (defaults to current UTC Unix ms).</summary>
    public long? BuildTimestamp { get; init; }
    /// <summary>Enables WebAssembly threading (<c>WasmEnableThreads=true</c>) for Web targets.</summary>
    public bool WasmThreads { get; init; }
    /// <summary>Forces linking <c>Icicle.Text.Fonts</c> and calling <c>BuiltInFonts.Register()</c> even where the Game is not seen to draw text.</summary>
    public bool IncludeFonts { get; init; }
    /// <summary>Whether <c>`</c> opens the Dev Console in the published Game.</summary>
    public bool DevConsole { get; init; }
    /// <summary>Whether the published desktop Game keeps a recording on the computer of the player when it fails.</summary>
    public bool CrashRecordings { get; init; } = true;
    /// <summary>Whether the published Game shows the logo and the name of the engine while it starts.</summary>
    public bool Splash { get; init; } = true;
    /// <summary>Is told from any thread how far the publish is.</summary>
    public IProgress<PublishProgress>? Progress { get; init; }
    public string? RuntimeIdentifier { get; init; }
    public string? RepoRoot { get; init; }
    public string? NativeBuildDir { get; init; }
    public IPlugin? GamePlugin { get; init; }
    public EnginePlugins? Engine { get; init; }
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
            ["target"] = Target.ToString().ToLowerInvariant(),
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

    // Screen messages need the fonts and are no Plugin of their own.
    private static readonly string[] TextTokens = ["Icicle.Text", "ScreenPrinter", "Screen.Print", "TextEngine", "BuiltInFonts"];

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

    public static string SharedLibFileName(string baseName) => NativeLibSearch.PlatformFileName(baseName);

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
        bool includePhysics = false,
        string? runtimeIdentifier = null)
    {
        var rid = runtimeIdentifier ?? ResolveCurrentRid();
        var target = new DesktopLibraryTarget(rid);
        var specs = new List<(string BaseName, string EnvVar)>(4)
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
        // A set override that names no file throws rather than letting another copy be packaged.
        var envPaths = specs.Select(s => NativeLibSearch.EnvOverridePath(s.BaseName, s.EnvVar, target.Name(s.BaseName)) is { } p ? Path.GetFullPath(p) : null).ToArray();
        foreach (var envPath in envPaths)
            AddDir(Path.GetDirectoryName(envPath));
        if (!string.IsNullOrEmpty(repoRoot))
        {
            var build = Path.Combine(repoRoot, "Native", "Build");
            AddDir(Path.Combine(build, rid));
            AddDir(Path.Combine(build, rid, "Release"));
            if (rid == ResolveCurrentRid())
            {
                AddDir(build);
                AddDir(Path.Combine(build, "Release"));
            }
        }
        if (rid == ResolveCurrentRid()) AddDir(AppContext.BaseDirectory);

        var found = new List<NamedArtifact>(specs.Count);
        var missing = new List<string>();
        for (var i = 0; i < specs.Count; i++)
        {
            var fileName = target.Name(specs[i].BaseName);
            var resolved = envPaths[i];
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
            {
                target.Check(resolved);
                found.Add(new NamedArtifact(fileName, resolved));
            }
            else
                missing.Add(fileName);
        }
        // Preserve the app-local VC++ runtime shipped beside the editor's MSVC-built libraries.
        if (target.Platform == "win")
        {
            string[] runtime =
            [
                "vcruntime140.dll", "vcruntime140_1.dll", "vcruntime140_threads.dll",
                "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll", "msvcp140_atomic_wait.dll",
                "msvcp140_codecvt_ids.dll", "concrt140.dll", "vccorlib140.dll",
            ];
            foreach (var file in runtime)
            {
                var path = searchDirs.Select(dir => Path.Combine(dir, file)).FirstOrDefault(File.Exists);
                if (path is null) continue;
                target.Check(path);
                found.Add(new NamedArtifact(file, path));
            }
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
            Path.Combine(repoRoot, "Native", "Desktop", "Licenses", "IRC_Composite-PublicDomain.txt"),
            Path.Combine(repoRoot, "Native", "Desktop", "Licenses", "miniaudio-MIT-0.txt"),
            Path.Combine(repoRoot, "Native", "Desktop", "Licenses", "stb_vorbis-MIT.txt"),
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

    /// <summary>Whether code draws text of its own, as far as the names in it tell.</summary>
    public static bool PrintsText(IEnumerable<string> sourceFiles) => sourceFiles.Any(static file =>
    {
        var text = File.ReadAllText(file, Encoding.UTF8);
        return TextTokens.Any(token => text.Contains(token, StringComparison.Ordinal));
    });

    private static readonly HashSet<string> EngineAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Icicle.Animation.dll",
        "Icicle.Audio.dll",
        "Icicle.Core.dll",
        "Icicle.Editor.dll",
        "Icicle.Cutscenes.dll",
        "Icicle.Generators.dll",
        "Icicle.Gpu.dll",
        "Icicle.Host.Browser.dll",
        "Icicle.Host.Desktop.dll",
        "Icicle.Host.Native.dll",
        "Icicle.Importers.dll",
        "Icicle.Nature.dll",
        "Icicle.Net.dll",
        "Icicle.Particles.dll",
        "Icicle.Physics.Jolt.dll",
        "Icicle.Physics.dll",
        "Icicle.Render.dll",
        "Icicle.Text.Fonts.dll",
        "Icicle.Text.dll",
        "Icicle.UI.dll",
        "Icicle.Vrm.dll",
        "Icicle.WebGpu.Native.dll",
        "Icicle.WebRunner.dll",
        "icicle.dll",
    };

    /// <summary>Generates the temporary self-contained NativeAOT Desktop <c>.csproj</c>.</summary>
    public static string GenerateDesktopCsproj(
        string assemblyName,
        string repoRoot,
        string codeDir,
        IReadOnlyList<string> sourceFiles,
        PublishFeatures features,
        IReadOnlyList<string>? userProjectRefs = null)
    {
        var sb = BeginCsproj("Microsoft.NET.Sdk", "Exe");
        sb.AppendLine($"    <AssemblyName>{EscapeXml(assemblyName)}</AssemblyName>");
        sb.AppendLine("    <StartupObject>Icicle.Published.Program</StartupObject>");
        AppendReleaseRuntimeProperties(sb);
        sb.AppendLine("    <PublishAot>true</PublishAot>");
        sb.AppendLine("    <StripSymbols>true</StripSymbols>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, repoRoot, DesktopBaseEngineProjects, features);
        AppendUserProjectReferences(sb, userProjectRefs);
        sb.AppendLine("  </ItemGroup>");
        AppendSourceIncludes(sb, codeDir, sourceFiles);
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>Generates the customer game library <c>.csproj</c> (<c>&lt;Name&gt;.Game.dll</c>) for desktop split mode.</summary>
    public static string GenerateDesktopSplitGameCsproj(
        string assemblyName,
        string repoRoot,
        string codeDir,
        IReadOnlyList<string> sourceFiles,
        PublishFeatures features,
        IReadOnlyList<string>? userProjectRefs = null)
    {
        var sb = BeginCsproj("Microsoft.NET.Sdk", "Library");
        sb.AppendLine($"    <AssemblyName>{EscapeXml(assemblyName)}.Game</AssemblyName>");
        sb.AppendLine("    <PublishReadyToRun>false</PublishReadyToRun>");
        sb.AppendLine("    <DebugType>none</DebugType>");
        sb.AppendLine("    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, repoRoot, DesktopBaseEngineProjects, features);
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
        PublishFeatures features)
    {
        var sb = BeginCsproj("Microsoft.NET.Sdk", "Exe");
        sb.AppendLine($"    <AssemblyName>{EscapeXml(assemblyName)}</AssemblyName>");
        sb.AppendLine("    <StartupObject>Icicle.Published.Program</StartupObject>");
        AppendReleaseRuntimeProperties(sb);
        sb.AppendLine("    <SelfContained>true</SelfContained>");
        sb.AppendLine("    <PublishReadyToRun>true</PublishReadyToRun>");
        sb.AppendLine("    <PublishSingleFile>false</PublishSingleFile>");
        sb.AppendLine("    <PublishTrimmed>false</PublishTrimmed>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        sb.AppendLine($"    <PublishReadyToRunExclude Include=\"{EscapeXml(assemblyName)}.dll\" />");
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, repoRoot, DesktopBaseEngineProjects, features);
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static StringBuilder BeginCsproj(string sdk, string? outputType = null, string framework = "net11.0")
    {
        var sb = new StringBuilder();
        sb.AppendLine($"<Project Sdk=\"{sdk}\">");
        sb.AppendLine("  <PropertyGroup>");
        if (outputType is not null)
            sb.AppendLine($"    <OutputType>{outputType}</OutputType>");
        sb.AppendLine($"    <TargetFramework>{framework}</TargetFramework>");
        sb.AppendLine(GameCompileSettings.MsBuildProperties);
        return sb;
    }

    private static void AppendReleaseRuntimeProperties(StringBuilder sb)
    {
        sb.AppendLine("    <InvariantGlobalization>true</InvariantGlobalization>");
        sb.AppendLine("    <DebuggerSupport>false</DebuggerSupport>");
        sb.AppendLine("    <EventSourceSupport>false</EventSourceSupport>");
    }

    /// <param name="host">The namespace of the published Game's Host.</param>
    private static string Usings(PublishFeatures features, string host)
    {
        IEnumerable<string> namespaces = ["Icicle.Core", host, .. CliEnginePlugins.Namespaces(features)];
        if (RegisterFonts(features).Length > 0) namespaces = namespaces.Append("Icicle.Text.Fonts");
        return string.Concat(namespaces.Distinct().Order(StringComparer.Ordinal).Select(static ns => $"using {ns};\n"));
    }

    /// <summary>The line of an entry point that brings the fonts; the UI Plugin brings them itself.</summary>
    private static string RegisterFonts(PublishFeatures features) =>
        features.Fonts && !features.Has(UiPlugin.PluginId) ? "        BuiltInFonts.Register();\n" : string.Empty;

    /// <summary>Generates the desktop split-mode entry point, whose Game comes from the Content Packs' assemblies.</summary>
    /// <param name="build">Names this build in its crash recordings; <see langword="null"/> for a Game that keeps none.</param>
    public static string GenerateDesktopSplitProgram(string appTitle, PublishFeatures features, string? build, bool splash = true) =>
        RenderDesktopProgram(appTitle, features, "null", build, splash);

    /// <summary>Generates the static Desktop entry point; a bundle with importers ships loose assets instead of Content Packs.</summary>
    /// <param name="build"><inheritdoc cref="GenerateDesktopSplitProgram" path="/param[@name='build']"/></param>
    public static string GenerateDesktopProgram(string gameExpr, string appTitle, PublishFeatures features, string? build, bool splash = true) =>
        RenderDesktopProgram(appTitle, features, $"static () => {gameExpr}", build, splash);

    private static string RenderDesktopProgram(string appTitle, PublishFeatures features, string gameFactory, string? build, bool splash)
    {
        var title = JsonUtil.ToCompactJson(JsonValue.Create(appTitle));
        var baked = features.Importers ? ", baked: false" : string.Empty;
        var named = build is null ? string.Empty : $", build: \"{build}\"";
        var bare = splash ? string.Empty : ", splash: false";
        return $$"""
            {{Usings(features, "Icicle.Host.Desktop")}}
            namespace Icicle.Published;

            public static class Program
            {
                public static Task<int> Main(string[] args)
                {
            {{RegisterFonts(features)}}        return PublishedDesktopGame.RunAsync(args, {{title}}, {{gameFactory}},
                    {{CliEnginePlugins.PublishedExpression(features, "        ")}}{{baked}}{{named}}{{bare}});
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
        PublishFeatures features,
        PublishProfile profile = PublishProfile.Aot,
        bool wasmThreads = false,
        IReadOnlyList<string>? userProjectRefs = null)
    {
        if (profile != PublishProfile.Aot)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "Web publishing only supports full AOT mode (--profile aot).");

        var sb = BeginCsproj("Microsoft.NET.Sdk.WebAssembly");
        sb.AppendLine("    <UseMonoRuntime>true</UseMonoRuntime>");
        sb.AppendLine("    <OverrideHtmlAssetPlaceholders>true</OverrideHtmlAssetPlaceholders>");
        AppendReleaseRuntimeProperties(sb);
        sb.AppendLine("    <PublishTrimmed>true</PublishTrimmed>");
        sb.AppendLine("    <RunAOTCompilation>true</RunAOTCompilation>");
        sb.AppendLine("    <WasmStripILAfterAOT>true</WasmStripILAfterAOT>");
        if (wasmThreads)
            sb.AppendLine("    <WasmEnableThreads>true</WasmEnableThreads>");
        sb.AppendLine($"    <AssemblyName>{EscapeXml(assemblyName)}</AssemblyName>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, repoRoot, WebBaseEngineProjects, features);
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
        IEnumerable<string> projects = [.. baseProjects, .. CliEnginePlugins.Projects(features)];
        if (features.Fonts) projects = projects.Append("Icicle.Text.Fonts");
        foreach (var proj in projects.Distinct(StringComparer.Ordinal))
            AppendProjectRef(sb, repoRoot, proj);

        // Only the Dev Console tells a player what a setting is for.
        if (!features.DevConsole)
            sb.AppendLine("    <RuntimeHostConfigurationOption Include=\"Icicle.Descriptions\" Value=\"false\" Trim=\"true\" />");
        var genPath = Path.Combine(repoRoot, "Src", "Icicle.Generators", "Icicle.Generators.csproj");
        sb.AppendLine($"    <ProjectReference Include=\"{EscapeXml(genPath)}\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" GlobalPropertiesToRemove=\"PublishAot;PublishReadyToRun;PublishTrimmed;PublishSingleFile;RunAOTCompilation;WasmEnableThreads;SelfContained;RuntimeIdentifier;TargetFramework\" />");
    }

    private static void AppendUserProjectReferences(StringBuilder sb, IReadOnlyList<string>? userProjectRefs)
    {
        if (userProjectRefs is null) return;
        foreach (var path in userProjectRefs)
            sb.AppendLine($"    <ProjectReference Include=\"{EscapeXml(path)}\" />");
    }

    private static void AppendProjectRef(StringBuilder sb, string repoRoot, string proj)
    {
        var path = Path.Combine(repoRoot, "Src", proj, $"{proj}.csproj");
        sb.AppendLine($"    <ProjectReference Include=\"{EscapeXml(path)}\" />");
    }

    /// <summary>Generates the browser WebAssembly boot class exported via <c>[JSExport]</c> for <c>main.js</c> and <c>worker.js</c>.</summary>
    public static string GenerateWebProgram(string gameExpr, PublishFeatures features)
    {
        var includeText = features.Fonts;
        var includeJolt = features.Has(JoltPhysicsPlugin.Name);
        var paramList = new List<string>(4) { "string bridgeUrl" };
        if (includeText) paramList.Add("string textWasmUrl");
        if (includeJolt) paramList.Add("string joltWasmUrl");
        paramList.Add("string rootUrl");
        var joltInit = includeJolt
            ? "        JoltPhysicsBackend.RegisterDefaultBridge(await BrowserJoltBridge.LoadAsync(bridgeUrl, joltWasmUrl).ConfigureAwait(false));\n"
            : string.Empty;
        var netInit = features.Has(NetPlugin.Instance.Name) ? "        await BrowserConnection.LoadAsync(bridgeUrl).ConfigureAwait(false);\n" : string.Empty;
        return $$"""
            using System.Runtime.InteropServices.JavaScript;
            using System.Runtime.Versioning;
            {{Usings(features, "Icicle.Host.Browser")}}
            namespace Icicle.Published.Web;

            public static class Program
            {
                public static void Main(string[] args) { }
            }

            [SupportedOSPlatform("browser")]
            public static partial class WebBoot
            {
                [JSExport]
                public static async Task BootAsync({{string.Join(", ", paramList)}})
                {
            {{joltInit}}{{netInit}}{{RegisterFonts(features)}}        await PublishedWebGame.BootAsync(bridgeUrl, {{(includeText ? "textWasmUrl" : "null")}}, rootUrl, static () => {{gameExpr}},
                    {{CliEnginePlugins.PublishedExpression(features, "        ")}}).ConfigureAwait(false);
                }
            }
            """;
    }

    private const string SplashStyle = """
              #splash {
                position: fixed;
                inset: 0;
                display: grid;
                place-items: center;
                background: #0d1015;
                pointer-events: none;
                transition: opacity 0.4s;
              }
              #splash.gone { opacity: 0; }
              #splash svg { width: min(36vw, 110vh); }

        """;

    // The logo with the name for a dark ground, as SplashScreen draws it.
    private const string SplashBody = """
            <div id="splash">
              <svg viewBox="0 0 725 256" role="img" aria-label="icicle">
                <linearGradient id="ice" gradientUnits="userSpaceOnUse" x1="0" y1="0" x2="0" y2="256"><stop stop-color="#58BDF7"/><stop offset="1" stop-color="#1A7AD2"/></linearGradient>
                <clipPath id="tile"><rect width="256" height="256" rx="60"/></clipPath>
                <g clip-path="url(#tile)">
                  <rect width="256" height="256" fill="url(#ice)"/>
                  <path d="M56-10H136L101.93 206.93A6 6 0 0 1 90.07 206.93Z" fill="#fff"/>
                  <path d="M148-10H214L186.89 131.14A6 6 0 0 1 175.11 131.14Z" fill="#fff" opacity=".8"/>
                </g>
                <g transform="translate(290 24) scale(.86)">
                  <g fill="#5BBCF5"><circle cx="31" cy="44" r="14.56"/><path d="M18 74H44L34.19 209.03A3.2 3.2 0 0 1 27.81 209.03Z"/><circle cx="184" cy="44" r="14.56"/><path d="M171 74H197L187.2 252.98A3.2 3.2 0 0 1 180.8 252.98Z"/><path d="M324 14H350L340.2 228.95A3.2 3.2 0 0 1 333.8 228.95Z"/></g>
                  <g fill="none" stroke="#EAF2F8" stroke-width="26"><path d="M145.8 99.2A40 40 0 1 0 145.8 154.8"/><path d="M298.8 99.2A40 40 0 1 0 298.8 154.8"/><path d="M383 127H463A40 40 0 1 0 451.8 154.8"/></g>
                </g>
              </svg>
            </div>

        """;

    /// <summary>Generates the default full-viewport <c>index.html</c> for published Web bundles.</summary>
    /// <param name="splash">Whether the page shows the logo and the name of the engine until the Game runs.</param>
    public static string GenerateWebIndexHtml(string title, bool splash = true) =>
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
                white-space: normal;
              }
              #error[hidden] { display: none; }
        {{(splash ? SplashStyle : "")}}              #reload { padding: 8px 14px; cursor: pointer; font: inherit; }
            </style>
            <script type="importmap"></script>
          </head>
          <body>
            <canvas id="icicle-canvas" tabindex="0" autofocus></canvas>
        {{(splash ? SplashBody : "")}}    <section id="error" role="alert" hidden>
              <strong id="summary"></strong>
              <p><code id="diagnostic"></code></p>
              <button id="reload" type="button">Reload game</button>
            </section>
            <script>
              const errorBox = document.querySelector('#error');
              const reload = document.querySelector('#reload');
              const splash = document.querySelector('#splash');
              function showFailure(code) {
                if (!errorBox.hidden) return;
                const step = typeof code === 'string' && /^ICICLE-STEP-[0-9]{1,10}$/.test(code);
                document.querySelector('#summary').textContent = step ? 'The game stopped.' : 'The game could not start.';
                document.querySelector('#diagnostic').textContent = step ? code : 'ICICLE-START';
                splash?.remove();
                errorBox.hidden = false;
                reload.focus();
              }
              reload.addEventListener('click', () => location.reload());
              window.addEventListener('icicle:failure', e => showFailure(e.detail));
              window.addEventListener('icicle:started', () => {
                splash?.addEventListener('transitionend', () => splash.remove());
                splash?.classList.add('gone');
              });
              window.addEventListener('error', e => {
                if (e.target instanceof HTMLScriptElement) showFailure('ICICLE-START');
              }, true);
            </script>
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
    public static string GenerateWebMainJs(bool includeTextWasm = true, bool wasmThreads = false, bool includeJoltWasm = false)
    {
        if (wasmThreads)
        {
            return """
                import { giveCanvasToWorker, reportFailure } from './icicle-browser.js';

                try {
                  // Workers do not inherit the document importmap, so resolve fingerprinted dotnet.js here.
                  const dotnetUrl = import.meta.resolve('./_framework/dotnet.js');
                  const worker = new Worker(new URL('./worker.js', import.meta.url), { type: 'module' });
                  giveCanvasToWorker('#icicle-canvas', worker, dotnetUrl);
                } catch {
                  reportFailure('ICICLE-START');
                }
                """;
        }

        var (urlLines, bootCall) = BuildWebBootLines(includeTextWasm, includeJoltWasm);
        return $$"""
            import { dotnet } from './_framework/dotnet.js';

            import { reportFailure, reportStarted } from './icicle-browser.js';

            try {
              const { getAssemblyExports, getConfig } = await dotnet.create();
              const config = getConfig();
              const exports = await getAssemblyExports(config.mainAssemblyName);
              const rootUrl = new URL('./', import.meta.url).href;
              const bridgeUrl = new URL('./icicle-browser.js', import.meta.url).href;
            {{urlLines}}  {{bootCall}}
              reportStarted();
            } catch {
              reportFailure('ICICLE-START');
            }
            """;
    }

    /// <summary>Generates the Dedicated Worker ES module entry point for threaded Web bundles.</summary>
    public static string GenerateWebWorkerJs(bool includeTextWasm = true, bool includeJoltWasm = false)
    {
        var (urlLines, bootCall) = BuildWebBootLines(includeTextWasm, includeJoltWasm);
        return $$"""
            import { receiveCanvas, reportFailure, reportStarted } from './icicle-browser.js';

            self.addEventListener('unhandledrejection', () => reportFailure('ICICLE-START'));

            try {
              const { dotnetUrl } = await receiveCanvas();

              // Marks this Dedicated Worker as the Mono runtime host instead of a spawned pthread worker.
              globalThis.dotnetSidecar = true;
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
              reportStarted();
            } catch {
              reportFailure('ICICLE-START');
            }
            """;
    }

    /// <summary>Publishes a Project as a standalone Desktop or static Web bundle, cleaning temporary directories in all paths.</summary>
    public static Task<PublishProjectResult> PublishProjectAsync(
        PublishProjectOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var mobile = options.Target is PublishTarget.Android or PublishTarget.Ios;
        var web = options.Target == PublishTarget.Web;
        if (!web && options.WasmThreads)
            throw CliFlagParser.UsageError("--wasm-threads is only valid for web bundles.");
        if (!options.CrashRecordings && options.Target != PublishTarget.Desktop)
            throw CliFlagParser.UsageError("Only desktop bundles keep crash recordings. Omit --no-crash-recordings.");
        if (mobile && (!options.Bake || options.RuntimeIdentifier is not null || options.Profile != PublishProfile.Aot))
            throw CliFlagParser.UsageError("Mobile project export requires packaged content. Omit --no-bake, --rid and --profile.");
        if (web && options.Profile != PublishProfile.Aot)
            throw CliFlagParser.UsageError("Web publishing only supports full AOT mode (--profile aot).");
        if (web && options.RuntimeIdentifier is not null)
            throw CliFlagParser.UsageError("--rid is only valid for desktop bundles.");
        if (!options.Bake && (web || options.Profile == PublishProfile.Split))
            throw CliFlagParser.UsageError(web
                ? "Web publishing requires packaged content (omit --no-bake)."
                : "Desktop split publishing requires packaged content (omit --no-bake).");

        var suffix = web || mobile ? options.Target.ToString().ToLowerInvariant() : options.RuntimeIdentifier ?? ResolveCurrentRid();
        if (!web && !mobile) new DesktopLibraryTarget(suffix).ValidateProfile(options.Profile);
        var repoRoot = options.RepoRoot ?? FindRepoRoot()
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate the Icicle engine source root (IcicleEngine.slnx).");
        var target = new PublishStageOptions(options.ProjectDir, options.OutDir, suffix, options.Name,
            options.Bake, options.GamePlugin, options.Engine ?? CliEnginePlugins.Default);

        var meter = new PublishMeter(options.Progress, options.Target, options.Profile);
        meter.Begin(PublishStep.Check);
        return PublishStage.WithPublishTargetAsync(target, async stage =>
        {
            var prepared = await PreparedProjectBuild.PrepareAsync(
                stage.ProjectDir, stage.Opened, repoRoot, includeImporters: !stage.ShouldBake,
                includeFonts: options.IncludeFonts, cancellationToken: cancellationToken, devConsole: options.DevConsole).ConfigureAwait(false);
            var tempDir = CreateTempStagingDir();
            try
            {
                var result = mobile
                    ? await ExportMobileAsync(options, stage, prepared, meter, cancellationToken).ConfigureAwait(false)
                    : web ? await PublishWebAsync(options, stage, prepared, tempDir, meter, cancellationToken).ConfigureAwait(false)
                    : await PublishDesktopAsync(options, stage, prepared, tempDir, suffix, meter, cancellationToken).ConfigureAwait(false);
                if (stage.ShouldBake && !mobile)
                    File.Copy(Path.Combine(stage.ProjectDir, ProjectManifestCodec.FileName),
                        Path.Combine(stage.StagingDir, ProjectManifestCodec.FileName), overwrite: true);
                return result;
            }
            finally
            {
                SafeDeleteDirectory(tempDir);
            }
        }, cancellationToken);
    }

    private static async Task<PublishProjectResult> PublishDesktopAsync(
        PublishProjectOptions options,
        PublishStageContext stage,
        PreparedProjectBuild prepared,
        string tempDir,
        string rid,
        PublishMeter meter,
        CancellationToken ct)
    {
        var repoRoot = prepared.RepoRoot;
        var features = prepared.Features;
        var profile = options.Profile;
        var runner = options.RunProcess ?? ((file, args, dir, token) => RunProcessAsync(file, args, dir, token, meter.Line));
        var (nativeLibs, missingLibs) = FindNativeLibraries(repoRoot, options.NativeBuildDir, features.Has(JoltPhysicsPlugin.Name), rid);
        if (missingLibs.Count > 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                $"Missing required native shared library for {ResolveCurrentRid()} to {rid} ({profile}): {string.Join(", ", missingLibs)}.",
                hint: $"Build target libraries into IcicleEngine/Native/Build/{rid}/ or set ICICLE_WGPU_NATIVE_LIB, ICICLE_DESKTOP_ADDON, ICICLE_TEXT_LIB, and ICICLE_JOLT_LIB.");
        }

        var bakedAssets = 0;
        long? buildTimestamp = null;
        var profileSlug = profile == PublishProfile.Split ? "split" : "aot";
        string? Build() => options.CrashRecordings ? $"{rid} {profileSlug} {buildTimestamp ?? options.BuildTimestamp ?? ContentPack.CurrentBuildTimestamp()}" : null;

        var exeName = rid.StartsWith("win", StringComparison.OrdinalIgnoreCase)
            ? $"{stage.Name}.exe"
            : stage.Name;
        var destExe = Path.Combine(stage.StagingDir, exeName);

        if (profile == PublishProfile.Split)
        {
            var bakeRes = await stage.BakeIntoAsync(
                stage.StagingDir,
                meter,
                ct,
                buildTimestamp: options.BuildTimestamp,
                buildCode: () => prepared.BuildCustomerAssembliesAsync(stage.Name, runner, ct, meter),
                codeHash: prepared.CodeHash).ConfigureAwait(false);
            bakedAssets = bakeRes.Assets;
            buildTimestamp = bakeRes.BuildTimestamp;

            var hostCsprojPath = Path.Combine(tempDir, $"{stage.Name}.csproj");
            var hostProgramPath = Path.Combine(tempDir, "Program.cs");
            var publishOut = Path.Combine(tempDir, "out");

            await File.WriteAllTextAsync(
                hostCsprojPath,
                GenerateDesktopSplitHostCsproj(stage.Name, repoRoot, features),
                Utf8NoBom,
                ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                hostProgramPath,
                GenerateDesktopSplitProgram(stage.Name, features, Build(), options.Splash),
                Utf8NoBom,
                ct).ConfigureAwait(false);

            meter.BeginBuild(PublishStep.Native, hostCsprojPath);
            _ = await RunDesktopDotnetPublishAsync(
                hostCsprojPath, stage.ProjectDir, profile, rid, publishOut, exeName, "desktop split host", runner, tempDir, ct).ConfigureAwait(false);
            meter.Begin(PublishStep.Bundle);
            CopyDirectoryRecursive(publishOut, stage.StagingDir, ct, excludePdb: true);
        }
        else
        {
            if (stage.ShouldBake)
            {
                var bakeRes = await stage.BakeIntoAsync(stage.StagingDir, meter, ct, buildTimestamp: options.BuildTimestamp, codeHash: prepared.CodeHash).ConfigureAwait(false);
                bakedAssets = bakeRes.Assets;
                buildTimestamp = bakeRes.BuildTimestamp;
            }
            else
            {
                meter.Begin(PublishStep.Content);
                await stage.CheckContentAsync(ct).ConfigureAwait(false);
                CopyUnbakedProject(stage.ProjectDir, stage.StagingDir, stage.OutputDir, ct);
            }

            var gameExpr = prepared.Entry.Expression;
            var csprojPath = Path.Combine(tempDir, $"{stage.Name}.csproj");
            var programPath = Path.Combine(tempDir, "Program.cs");
            var publishOut = Path.Combine(tempDir, "out");

            await File.WriteAllTextAsync(
                csprojPath,
                GenerateDesktopCsproj(stage.Name, repoRoot, prepared.CodeDir, prepared.Sources, features, prepared.UserProjectRefs),
                Utf8NoBom,
                ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                programPath,
                GenerateDesktopProgram(gameExpr, stage.Name, features, Build(), options.Splash),
                Utf8NoBom,
                ct).ConfigureAwait(false);

            meter.BeginBuild(PublishStep.Code, csprojPath);
            var builtExe = await RunDesktopDotnetPublishAsync(
                csprojPath, stage.ProjectDir, profile, rid, publishOut, exeName, "desktop executable", runner, tempDir, ct).ConfigureAwait(false);
            meter.Begin(PublishStep.Bundle);
            File.Copy(builtExe, destExe, overwrite: true);
        }
        if (!OperatingSystem.IsWindows())
            SetExecutableBit(destExe);

        foreach (var lib in nativeLibs)
        {
            var path = Path.Combine(stage.StagingDir, lib.FileName);
            File.Copy(lib.SourcePath, path, overwrite: true);
            new DesktopLibraryTarget(rid).Check(path);
        }

        var licenses = FindLicenseFiles(repoRoot, includePhysics: features.Has(JoltPhysicsPlugin.Name));
        if (licenses.Count > 0)
        {
            var licDir = Path.Combine(stage.StagingDir, "LICENSES");
            Directory.CreateDirectory(licDir);
            foreach (var lic in licenses)
                File.Copy(lic.SourcePath, Path.Combine(licDir, lic.FileName), overwrite: true);
        }

        return new PublishProjectResult(PublishTarget.Desktop, stage.OutputDir, Path.Combine(stage.OutputDir, exeName), bakedAssets, profileSlug, buildTimestamp);
    }

    private static async Task<string> RunDesktopDotnetPublishAsync(
        string csprojPath,
        string projectDir,
        PublishProfile profile,
        string rid,
        string publishOut,
        string exeName,
        string targetLabel,
        PublishProcessRunner runner,
        string workingDir,
        CancellationToken ct)
    {
        var artifactsDir = PublishCacheDir(projectDir, "desktop", profile);
        var pubArgs = new List<string>
        {
            "publish",
            csprojPath,
            "-c", "Release",
            "-r", rid,
            "-p:IcicleExcludeRoslyn=true",
            "-p:UseArtifactsOutput=true",
            $"-p:ArtifactsPath={artifactsDir}",
            "-o", publishOut,
        };
        var proc = await runner("dotnet", pubArgs, workingDir, ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new IcicleError("icicle.build_failed", $"Failed to publish {targetLabel}: {FormatProcessFailure(proc)}");

        var builtExe = Path.Combine(publishOut, exeName);
        if (!File.Exists(builtExe))
            throw new IcicleError("icicle.build_failed", $"Expected published executable \"{exeName}\" was not produced.");
        return builtExe;
    }

    internal static async Task<(Dictionary<string, byte[]> Assemblies, ContentGameEntry GameEntry)> BuildCustomerAssembliesAsync(
        PreparedProjectBuild prepared,
        string bundleName,
        PublishProcessRunner runner,
        CancellationToken ct,
        PublishMeter? meter = null)
    {
        var entry = prepared.Entry;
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
                GenerateDesktopSplitGameCsproj(bundleName, prepared.RepoRoot, prepared.CodeDir, prepared.Sources, prepared.Features, prepared.UserProjectRefs),
                Utf8NoBom,
                ct).ConfigureAwait(false);

            var cacheDir = PublishCacheDir(prepared.ProjectDir, "desktop-game", PublishProfile.Split);
            var buildArgs = new List<string>
            {
                "build",
                gameCsprojPath,
                "-c", "Release",
                "-p:IcicleExcludeRoslyn=true",
                "-p:UseArtifactsOutput=true",
                $"-p:ArtifactsPath={cacheDir}",
                "-o", gameOut,
            };
            meter?.BeginBuild(PublishStep.Code, gameCsprojPath);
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
                var fileName = dll.Name;
                var isEntry = string.Equals(fileName, entryAsmFile, StringComparison.OrdinalIgnoreCase);
                if (!isEntry && EngineAssemblyNames.Contains(fileName))
                    continue;
                if (!AssetManifest.IsSafeAssemblyName(fileName))
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"Unsafe customer assembly name \"{fileName}\".");

                assemblies[isEntry ? entryAsmFile : fileName] = await File.ReadAllBytesAsync(dll.FullName, ct).ConfigureAwait(false);
            }

            if (!assemblies.ContainsKey(entryAsmFile))
                throw new IcicleError("icicle.build_failed", $"Expected customer entry assembly \"{entryAsmFile}\" was not produced.");

            return (assemblies, new ContentGameEntry(entryAsmFile, entry.Type, entry.Member));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    internal static PublishProcessRunner DefaultProcessRunner => static (file, args, dir, ct) => RunProcessAsync(file, args, dir, ct);

    private static async Task<PublishProjectResult> PublishWebAsync(
        PublishProjectOptions options,
        PublishStageContext stage,
        PreparedProjectBuild prepared,
        string tempDir,
        PublishMeter meter,
        CancellationToken ct)
    {
        var repoRoot = prepared.RepoRoot;
        var profile = options.Profile;
        var runner = options.RunProcess ?? ((file, args, dir, token) => RunProcessAsync(file, args, dir, token, meter.Line));
        var browserJs = FindWebAsset(repoRoot,
            Path.Combine("Src", "Icicle.WebRunner", "wwwroot", "icicle-browser.js"),
            Path.Combine("Src", "Icicle.Host.Browser", "wwwroot", "icicle-browser.js"))
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate icicle-browser.js in the repository.");

        var codeDir = prepared.CodeDir;
        var sources = prepared.Sources;
        var userRefs = prepared.UserProjectRefs;
        var features = prepared.Features;
        var gameExpr = prepared.Entry.Expression;
        // The page resolves the start Scene when it boots; resolving it here fails the publish instead.
        _ = await stage.Opened.GetStartScenePathAsync().ConfigureAwait(false);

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
                GenerateWebIndexHtml(stage.Name, options.Splash),
                Utf8NoBom,
                ct).ConfigureAwait(false);
        }

        var includeText = features.Fonts;
        var includeJolt = features.Has(JoltPhysicsPlugin.Name);
        if (features.Has(NetPlugin.Instance.Name))
            File.Copy(Path.Combine(Path.GetDirectoryName(browserJs)!, "icicle-net.js"), Path.Combine(wwwroot, "icicle-net.js"));

        await File.WriteAllTextAsync(
            Path.Combine(wwwroot, "main.js"),
            GenerateWebMainJs(includeText, options.WasmThreads, includeJolt),
            Utf8NoBom,
            ct).ConfigureAwait(false);
        if (options.WasmThreads)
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
            GenerateWebCsproj(stage.Name, repoRoot, codeDir, sources, features, profile, options.WasmThreads, userRefs),
            Utf8NoBom,
            ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(
            programPath,
            GenerateWebProgram(gameExpr, features),
            Utf8NoBom,
            ct).ConfigureAwait(false);

        // Bake before calling dotnet publish so broken asset refs fail fast.
        var bakeRes = await stage.BakeIntoAsync(
            stage.StagingDir,
            meter,
            ct,
            buildTimestamp: options.BuildTimestamp,
            writePackIndex: true,
            codeHash: prepared.CodeHash).ConfigureAwait(false);
        var bakedAssets = bakeRes.Assets;

        var artifactsDir = PublishCacheDir(stage.ProjectDir, options.WasmThreads ? "web-mt" : "web", profile);
        var pubArgs = new[]
        {
            "publish",
            csprojPath,
            "-c", "Release",
            "-p:UseArtifactsOutput=true",
            $"-p:ArtifactsPath={artifactsDir}",
            "-o", publishOut,
        };
        meter.BeginBuild(PublishStep.Code, csprojPath);
        var proc = await runner("dotnet", pubArgs, tempDir, ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            var detail = FormatProcessFailure(proc);
            throw new IcicleError("icicle.build_failed", $"Failed to publish web bundle: {detail}");
        }
        meter.Begin(PublishStep.Bundle);

        CopyDirectoryRecursive(wwwroot, stage.StagingDir, ct);
        var publishedWwwroot = Path.Combine(publishOut, "wwwroot");
        if (Directory.Exists(publishedWwwroot))
            CopyDirectoryRecursive(publishedWwwroot, stage.StagingDir, ct);
        if (!includeText)
        {
            foreach (var file in new[] { "icicle-text.wasm", "icicle-text.wasm.br", "icicle-text.wasm.gz" })
                File.Delete(Path.Combine(stage.StagingDir, file));
        }
        if (!includeJolt)
        {
            foreach (var file in new[] { "icicle-jolt.wasm", "icicle-jolt.wasm.br", "icicle-jolt.wasm.gz" })
                File.Delete(Path.Combine(stage.StagingDir, file));
        }
        if (!options.WasmThreads)
        {
            foreach (var file in new[] { "worker.js", "worker.js.br", "worker.js.gz" })
                File.Delete(Path.Combine(stage.StagingDir, file));
        }

        var webLicDir = Path.Combine(repoRoot, "Native", "Text", "Licenses");
        if (Directory.Exists(webLicDir))
        {
            var destLicDir = Path.Combine(stage.StagingDir, "LICENSES");
            Directory.CreateDirectory(destLicDir);
            foreach (var licPath in Directory.EnumerateFiles(webLicDir))
                File.Copy(licPath, Path.Combine(destLicDir, Path.GetFileName(licPath)), overwrite: true);
        }
        if (includeJolt)
        {
            var joltLic = Path.Combine(repoRoot, "Native", "Jolt", "Licenses", "JoltPhysics-MIT.txt");
            if (File.Exists(joltLic))
            {
                var destLicDir = Path.Combine(stage.StagingDir, "LICENSES");
                Directory.CreateDirectory(destLicDir);
                File.Copy(joltLic, Path.Combine(destLicDir, "JoltPhysics-MIT.txt"), overwrite: true);
            }
        }

        var entryHtml = Path.Combine(stage.OutputDir, "index.html");
        return new PublishProjectResult(PublishTarget.Web, stage.OutputDir, entryHtml, bakedAssets, BuildTimestamp: bakeRes.BuildTimestamp);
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
            sb.AppendLine($"    <Compile Include=\"{EscapeXml(file)}\" Link=\"game/{EscapeXml(rel)}\" />");
        }
        sb.AppendLine("  </ItemGroup>");
    }

    internal static void ValidateBundleName(string name)
    {
        if (!ContentPackPatch.IsSafeBundleName(name))
            throw CliFlagParser.UsageError($"Invalid bundle name \"{name}\".");
    }

    private static void CopyUnbakedProject(string sourceRoot, string destRoot, string outputDir, CancellationToken ct)
    {
        foreach (var entry in new DirectoryInfo(sourceRoot).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (CopyExcluded.Contains(entry.Name)) continue;
            if (PublishStage.IsLeftover(entry.Name)) continue;
            if (PublishStage.ContainsPath(entry.FullName, destRoot) || PublishStage.ContainsPath(entry.FullName, outputDir)) continue;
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
        CancellationToken ct,
        Action<string>? onLine = null)
    {
        static async Task<string> ReadAsync(StreamReader from, Action<string>? onLine, CancellationToken ct)
        {
            var text = new StringBuilder();
            while (await from.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                text.AppendLine(line);
                onLine?.Invoke(line);
            }
            return text.ToString();
        }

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
        var stdoutTask = ReadAsync(proc.StandardOutput, onLine, ct);
        var stderrTask = ReadAsync(proc.StandardError, null, ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return new PublishProcessResult(proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static string EscapeXml(string value) => SecurityElement.Escape(value) ?? value;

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
