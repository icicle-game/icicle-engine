using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Host.Native;
using Icicle.IO;

namespace Icicle.Cli;

public enum PublishTarget
{
    Desktop,
    Web,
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
    /// <summary>When <see langword="true"/> (default), desktop publishing passes <c>-p:PublishAot=true</c>; otherwise <c>-p:SelfContained=true</c>.</summary>
    public bool Aot { get; init; } = true;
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
    int BakedAssets)
{
    public JsonObject ToJson() =>
        new()
        {
            ["ok"] = true,
            ["target"] = Target == PublishTarget.Web ? "web" : "desktop",
            ["outputDir"] = OutputDir,
            ["entry"] = Entry,
            ["bakedAssets"] = BakedAssets,
        };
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
        "baked",
        "dist",
        "node_modules",
        "bin",
        "obj",
        "package.json",
        "bun.lock",
        "tsconfig.json",
    };

    private static readonly string[] DesktopEngineProjects =
    [
        "Icicle.Core",
        "Icicle.Gpu",
        "Icicle.Text",
        "Icicle.Render",
        "Icicle.Audio",
        "Icicle.Physics",
        "Icicle.Physics.Bepu",
        "Icicle.UI",
        "Icicle.IO",
        "Icicle.WebGpu.Native",
        "Icicle.Host.Native",
        "Icicle.Host.Desktop",
    ];

    private static readonly string[] WebEngineProjects =
    [
        "Icicle.Core",
        "Icicle.Gpu",
        "Icicle.Text",
        "Icicle.Render",
        "Icicle.Audio",
        "Icicle.Physics",
        "Icicle.Physics.Bepu",
        "Icicle.UI",
        "Icicle.Host.Browser",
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

    /// <summary>Locates the engine repository root containing <c>IcicleEngine.slnx</c> or <c>src/Icicle.Core</c>.</summary>
    public static string? FindRepoRoot(string? startDir = null)
    {
        foreach (var seed in new[] { startDir, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrEmpty(seed)) continue;
            var dir = new DirectoryInfo(Path.GetFullPath(seed));
            for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")) ||
                    File.Exists(Path.Combine(dir.FullName, "src", "Icicle.Core", "Icicle.Core.csproj")))
                {
                    return dir.FullName;
                }
            }
        }
        return null;
    }

    /// <summary>Collects required native desktop shared libraries alongside their missing filenames.</summary>
    public static (IReadOnlyList<NamedArtifact> Found, IReadOnlyList<string> Missing) FindNativeLibraries(
        string? repoRoot = null,
        string? nativeBuildDir = null)
    {
        var specs = new (string BaseName, string? EnvVar)[]
        {
            ("wgpu_native", null),
            ("icicle_webgpu", "ICICLE_WEBGPU_LIB"),
            ("icicle_desktop", "ICICLE_DESKTOP_ADDON"),
            ("icicle_text", "ICICLE_TEXT_LIB"),
        };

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
            AddDir(Path.Combine(repoRoot, "native", "build"));
            AddDir(Path.Combine(repoRoot, "native", "build", "Release"));
        }
        AddDir(AppContext.BaseDirectory);

        var found = new List<NamedArtifact>(specs.Length);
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
    public static IReadOnlyList<NamedArtifact> FindLicenseFiles(string? repoRoot)
    {
        if (string.IsNullOrEmpty(repoRoot)) return [];
        var candidates = new[]
        {
            Path.Combine(repoRoot, "native", "webgpu", "LICENSE.wgpu-native-APACHE"),
            Path.Combine(repoRoot, "native", "webgpu", "LICENSE.wgpu-native-MIT"),
            Path.Combine(repoRoot, "native", "desktop", "LICENSES", "GLFW-Zlib.txt"),
            Path.Combine(repoRoot, "native", "desktop", "LICENSES", "miniaudio-MIT-0.txt"),
            Path.Combine(repoRoot, "native", "text", "LICENSES", "FTL.txt"),
            Path.Combine(repoRoot, "native", "text", "LICENSES", "HarfBuzz-MIT.txt"),
            Path.Combine(repoRoot, "native", "text", "LICENSES", "Lucide-ISC.txt"),
            Path.Combine(repoRoot, "native", "text", "LICENSES", "OFL-1.1-Inter.txt"),
            Path.Combine(repoRoot, "native", "text", "LICENSES", "OFL-1.1-JetBrainsMono.txt"),
            Path.Combine(repoRoot, "native", "text", "LICENSES", "OFL-1.1-NotoSansSC.txt"),
        };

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
    /// Discovers a zero-reflection C# expression creating the Project's Game <see cref="IPlugin"/>
    /// (<c>CreatePlugin()</c>, <c>Default</c>, or parameterless constructor) so generated published
    /// entry points remain fully NativeAOT-compatible.
    /// </summary>
    public static string DiscoverGameEntryExpression(
        IReadOnlyList<string> sourceFiles,
        string? entryScriptPath = null)
    {
        var stem = string.IsNullOrEmpty(entryScriptPath) ? null : Path.GetFileNameWithoutExtension(entryScriptPath);
        var candidates = new List<(int Priority, string TypeName, string Expr)>();

        foreach (var file in sourceFiles)
        {
            if (!File.Exists(file)) continue;
            var text = File.ReadAllText(file, Encoding.UTF8);
            var nsMatch = NamespaceRegex().Match(text);
            var ns = nsMatch.Success ? nsMatch.Groups[1].Value : null;

            foreach (Match m in TypeDeclRegex().Matches(text))
            {
                var modifiers = m.Groups[1].Value;
                var typeName = m.Groups[2].Value;
                var bases = m.Groups[3].Value;
                var fqn = ns is null ? $"global::{typeName}" : $"global::{ns}.{typeName}";
                var isEntryMatch = !string.IsNullOrEmpty(stem) &&
                    (string.Equals(typeName, stem, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(typeName, $"{stem}Plugin", StringComparison.OrdinalIgnoreCase));
                var basePrio = isEntryMatch ? 0 : 10;

                var body = ExtractTypeBody(text, m.Index + m.Length);
                if (CreatePluginMethodRegex().IsMatch(body))
                {
                    candidates.Add((basePrio + 0, fqn, $"{fqn}.CreatePlugin()"));
                    continue;
                }
                if (DefaultMemberRegex().IsMatch(body))
                {
                    candidates.Add((basePrio + 1, fqn, $"{fqn}.Default"));
                    continue;
                }
                var isAbstractOrStatic = modifiers.Contains("abstract", StringComparison.Ordinal) ||
                                         modifiers.Contains("static", StringComparison.Ordinal);
                if (!isAbstractOrStatic && ImplementsPluginRegex().IsMatch(bases))
                {
                    candidates.Add((basePrio + 2, fqn, $"new {fqn}()"));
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
        return candidates[0].Expr;
    }

    private static string ExtractTypeBody(string text, int startAfterHeader)
    {
        var brace = text.IndexOf('{', startAfterHeader);
        if (brace < 0) return string.Empty;
        var depth = 0;
        for (var i = brace; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}')
            {
                depth--;
                if (depth == 0) return text[(brace + 1)..i];
            }
        }
        return text[(brace + 1)..];
    }

    /// <summary>Generates the temporary self-contained Desktop <c>.csproj</c> (NativeAOT by default).</summary>
    public static string GenerateDesktopCsproj(
        string assemblyName,
        string repoRoot,
        string codeDir,
        IReadOnlyList<string> sourceFiles,
        bool aot = true,
        bool includeImporters = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <OutputType>Exe</OutputType>");
        sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
        sb.AppendLine("    <LangVersion>latest</LangVersion>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        sb.AppendLine("    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>");
        sb.AppendLine($"    <AssemblyName>{EscapeXml(assemblyName)}</AssemblyName>");
        sb.AppendLine("    <StartupObject>Icicle.Published.Program</StartupObject>");
        if (aot)
        {
            sb.AppendLine("    <PublishAot>true</PublishAot>");
            sb.AppendLine("    <InvariantGlobalization>false</InvariantGlobalization>");
        }
        else
        {
            sb.AppendLine("    <SelfContained>true</SelfContained>");
            sb.AppendLine("    <PublishSingleFile>true</PublishSingleFile>");
        }
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        foreach (var proj in DesktopEngineProjects)
        {
            var path = Path.Combine(repoRoot, "src", proj, $"{proj}.csproj");
            sb.AppendLine($"    <ProjectReference Include=\"{EscapeXml(path)}\" />");
        }
        if (includeImporters)
        {
            var imp = Path.Combine(repoRoot, "src", "Icicle.Importers", "Icicle.Importers.csproj");
            sb.AppendLine($"    <ProjectReference Include=\"{EscapeXml(imp)}\" />");
        }
        sb.AppendLine("  </ItemGroup>");
        AppendSourceIncludes(sb, codeDir, sourceFiles);
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>Generates the static Desktop entry point supporting both windowed and <c>--headless</c> runs.</summary>
    public static string GenerateDesktopProgram(string gameExpr, string appTitle, bool includeImporters = false)
    {
        var importersUsing = includeImporters ? "using Icicle.Importers;\n" : string.Empty;
        var importersLine = includeImporters ? "        ImportersPlugin.Instance,\n" : string.Empty;
        var safeTitle = JsonUtil.ToCompactJson(JsonValue.Create(appTitle));
        return $$"""
            using System.Globalization;
            using System.Runtime.InteropServices;
            using System.Text;
            using Icicle.Audio;
            using Icicle.Core;
            using Icicle.Gpu;
            using Icicle.Host.Desktop;
            using Icicle.Host.Native;
            {{importersUsing}}using Icicle.Physics;
            using Icicle.Physics.Bepu;
            using Icicle.Render;
            using Icicle.Render.Extract;
            using Icicle.Render.Upscale;
            using Icicle.UI;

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

                    for (var i = 0; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "-h":
                            case "--help":
                                Console.WriteLine($"{title}\nOptions: --headless --software --adapter <hardware|software> --frames <n> --dt <sec> --width <px> --height <px> --title <text> --upscaler <mode> --scene <path>");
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
                        }
                    }

                    using var cts = new CancellationTokenSource();
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
                    using var sigTerm = OperatingSystem.IsWindows()
                        ? null
                        : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; cts.Cancel(); });

                    var bundleDir = AppContext.BaseDirectory;
                    var game = {{gameExpr}};
                    var bundled = await GameLoader.OpenBundledProjectAsync(bundleDir, game, baked: {{(includeImporters ? "false" : "true")}}, cancellationToken: cts.Token).ConfigureAwait(false);
                    IReadOnlyList<PluginRef> extras =
                    [
                        RenderPlugins.Default,
                        AudioPlugin.Instance,
                        PhysicsPlugin.Instance,
                        BepuPhysicsPlugin.Instance,
                        UiPlugin.Plugin,
            {{importersLine}}        ];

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
                        WrapHost = static h => new PublishedRenderHost(h),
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

                private sealed class PublishedRenderHost(NativeHost inner) : IRenderHost
                {
                    public string? Name => inner.Name;
                    public bool SharedMemory => inner.SharedMemory;
                    public bool Threads => inner.Threads;
                    public bool CanBlock => inner.CanBlock;
                    public int CoreBudget => inner.CoreBudget;
                    public double? Now() => inner.Now();
                    public double? TimeOrigin => inner.TimeOrigin;
                    public IHostFiles? Files => inner.Files;
                    public bool AssignIds => inner.AssignIds;
                    public IHostInput? Input => inner.Input;
                    public IHostAudio? Audio => inner.Audio;
                    public IHostStorage? Storage => inner.Storage;
                    public Func<Task<IGpuDevice>>? SharedDeviceFactory => inner.GpuDevice;
                    public string GpuBackend => inner.GpuBackend;
                    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets => inner.PresentationTargets;
                    public Func<string, Icicle.Render.Extract.RgbaImage, Task>? WriteImageAsync =>
                        inner.Files is null ? null : (path, img) => inner.WriteImageAsync(path, new Icicle.Host.Native.RgbaImage(img.Width, img.Height, img.Pixels));
                    public Func<string, Task<HostFontFile?>>? FallbackFontAsync =>
                        inner.FontFallback is null
                            ? null
                            : text => !string.IsNullOrEmpty(text) && Rune.DecodeFromUtf16(text, out var r, out _) == System.Buffers.OperationStatus.Done
                                ? inner.FontFallback((uint)r.Value)
                                : Task.FromResult<HostFontFile?>(null);
                    public INativeUpscaler? Upscaler => null;
                }
            }
            """;
    }

    /// <summary>
    /// Generates the temporary <c>Microsoft.NET.Sdk.WebAssembly</c> <c>.csproj</c> using Mono runtime.
    /// Intentionally omits <c>&lt;RuntimeIdentifier&gt;</c> per SDK requirements.
    /// </summary>
    public static string GenerateWebCsproj(
        string assemblyName,
        string repoRoot,
        string codeDir,
        IReadOnlyList<string> sourceFiles,
        bool includeImporters = false)
    {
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
        sb.AppendLine($"    <AssemblyName>{EscapeXml(assemblyName)}</AssemblyName>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        foreach (var proj in WebEngineProjects)
        {
            var path = Path.Combine(repoRoot, "src", proj, $"{proj}.csproj");
            sb.AppendLine($"    <ProjectReference Include=\"{EscapeXml(path)}\" />");
        }
        if (includeImporters)
        {
            var imp = Path.Combine(repoRoot, "src", "Icicle.Importers", "Icicle.Importers.csproj");
            sb.AppendLine($"    <ProjectReference Include=\"{EscapeXml(imp)}\" />");
        }
        sb.AppendLine("  </ItemGroup>");
        AppendSourceIncludes(sb, codeDir, sourceFiles);
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    /// <summary>Generates the browser WebAssembly boot class exported via <c>[JSExport]</c>.</summary>
    public static string GenerateWebProgram(
        string gameExpr,
        string assetsDir = "assets",
        string codeDir = "src",
        string? startSceneRel = null,
        bool includeImporters = false)
    {
        var importersUsing = includeImporters ? "using Icicle.Importers;\n" : string.Empty;
        var importersLine = includeImporters ? "                    ImportersPlugin.Instance,\n" : string.Empty;
        var assetsLit = JsonUtil.ToCompactJson(JsonValue.Create(assetsDir));
        var codeLit = JsonUtil.ToCompactJson(JsonValue.Create(codeDir));
        var sceneLit = startSceneRel is null ? "null" : JsonUtil.ToCompactJson(JsonValue.Create(startSceneRel));
        return $$"""
            using System.Runtime.InteropServices.JavaScript;
            using System.Runtime.Versioning;
            using System.Text;
            using Icicle.Audio;
            using Icicle.Core;
            using Icicle.Core.Protocol;
            using Icicle.Gpu;
            using Icicle.Host.Browser;
            {{importersUsing}}using Icicle.Physics;
            using Icicle.Physics.Bepu;
            using Icicle.Render;
            using Icicle.Render.Extract;
            using Icicle.Text;
            using Icicle.UI;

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
                public static async Task BootAsync(string bridgeUrl, string textWasmUrl, string rootUrl)
                {
                    var bridge = await BrowserInterop.CreateBridgeAsync(bridgeUrl).ConfigureAwait(false);
                    var textBackend = await BrowserTextBackend.LoadAsync(bridge, textWasmUrl).ConfigureAwait(false);
                    TextEngine.RegisterDefaultBackendFactory(() => Task.FromResult<ITextRasterBackend>(textBackend));

                    var baked = await BrowserBakedAssets.LoadAsync(bridge, rootUrl).ConfigureAwait(false);
                    var game = {{gameExpr}};
                    var host = new BrowserAppHost(bridge);
                    s_host = host;

                    await host.MountAsync(new BrowserAppMountOptions(
                        "main",
                        (browserHost, mode, exec) => App.Create(new AppOptions(
                        [
                            InspectionPlugin.Instance,
                            StoragePlugin.Instance,
                            baked.CreatePlugin({{assetsLit}}, {{codeLit}}),
                            RenderPlugins.Default,
                            AudioPlugin.Instance,
                            PhysicsPlugin.Instance,
                            BepuPhysicsPlugin.Instance,
                            UiPlugin.Plugin,
            {{importersLine}}                PluginRef.From(game),
                        ],
                        Host: new BrowserRenderHost(browserHost),
                        Mode: mode,
                        ExecutorMode: exec)),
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

                private sealed class BrowserRenderHost(BrowserHost inner) : IRenderHost
                {
                    public string? Name => inner.Name;
                    public bool SharedMemory => inner.SharedMemory;
                    public bool Threads => inner.Threads;
                    public bool CanBlock => inner.CanBlock;
                    public int CoreBudget => inner.CoreBudget;
                    public double? Now() => inner.Now();
                    public double? TimeOrigin => inner.TimeOrigin;
                    public IHostFiles? Files => inner.Files;
                    public bool AssignIds => inner.AssignIds;
                    public IHostInput? Input => inner.Input;
                    public IHostAudio? Audio => inner.Audio;
                    public IHostStorage? Storage => inner.Storage;
                    public IGpu? Gpu => inner.Gpu;
                    public string GpuBackend => "webgpu";
                    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets =>
                        inner.PresentationTargets.ToDictionary(static kv => kv.Key, static kv => (IPresentationTarget)kv.Value, StringComparer.Ordinal);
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

    /// <summary>Generates the default ES module bootstrap script for published Web bundles.</summary>
    public static string GenerateWebMainJs() =>
        """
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
          const textWasmUrl = new URL('./icicle-text.wasm', import.meta.url).href;
          await exports.Icicle.Published.Web.WebBoot.BootAsync(bridgeUrl, textWasmUrl, rootUrl);
        } catch (err) {
          const message = err instanceof Error ? `${err.name}: ${err.message}` : String(err);
          showError(message);
          console.error('[icicle] web boot failed:', err);
        }
        """;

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
        var repoRoot = options.RepoRoot ?? FindRepoRoot()
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate the Icicle engine source root (IcicleEngine.slnx).");
        var rid = string.IsNullOrEmpty(options.RuntimeIdentifier) ? ResolveCurrentRid() : options.RuntimeIdentifier;

        var (nativeLibs, missingLibs) = FindNativeLibraries(repoRoot, options.NativeBuildDir);
        if (missingLibs.Count > 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                $"Missing required native shared library \"{missingLibs[0]}\".",
                hint: "Build native libraries into native/build/ or set ICICLE_WEBGPU_LIB, ICICLE_DESKTOP_ADDON, and ICICLE_TEXT_LIB.");
        }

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
                var gameExpr = DiscoverGameEntryExpression(sources, entryFull);

                if (Directory.Exists(stage.OutputDir))
                    Directory.Delete(stage.OutputDir, recursive: true);
                Directory.CreateDirectory(stage.OutputDir);

                var bakedAssets = 0;
                if (stage.ShouldBake)
                {
                    bakedAssets = await stage.BakeIntoAsync(stage.OutputDir, ct).ConfigureAwait(false);
                    File.Copy(
                        Path.Combine(stage.ProjectDir, ProjectManifestCodec.FileName),
                        Path.Combine(stage.OutputDir, ProjectManifestCodec.FileName),
                        overwrite: true);

                    var webLicDir = Path.Combine(repoRoot, "native", "text", "LICENSES");
                    if (Directory.Exists(webLicDir))
                    {
                        var destLicDir = Path.Combine(stage.OutputDir, "LICENSES");
                        Directory.CreateDirectory(destLicDir);
                        foreach (var licPath in Directory.EnumerateFiles(webLicDir))
                            File.Copy(licPath, Path.Combine(destLicDir, Path.GetFileName(licPath)), overwrite: true);
                    }
                }
                else
                {
                    CopyUnbakedProject(stage.ProjectDir, stage.OutputDir, ct);
                }

                var tempDir = CreateTempStagingDir();
                try
                {
                    var csprojPath = Path.Combine(tempDir, $"{stage.Name}.csproj");
                    var programPath = Path.Combine(tempDir, "Program.cs");
                    var publishOut = Path.Combine(tempDir, "out");

                    await File.WriteAllTextAsync(
                        csprojPath,
                        GenerateDesktopCsproj(stage.Name, repoRoot, codeDir, sources, options.Aot, includeImporters: !stage.ShouldBake),
                        Utf8NoBom,
                        ct).ConfigureAwait(false);
                    await File.WriteAllTextAsync(
                        programPath,
                        GenerateDesktopProgram(gameExpr, stage.Name, includeImporters: !stage.ShouldBake),
                        Utf8NoBom,
                        ct).ConfigureAwait(false);

                    var artifactsDir = Path.Combine(tempDir, "artifacts");
                    var pubArgs = new List<string>
                    {
                        "publish",
                        csprojPath,
                        "-c", "Release",
                        "-r", rid,
                        options.Aot ? "-p:PublishAot=true" : "-p:SelfContained=true",
                        "-p:UseArtifactsOutput=true",
                        $"-p:ArtifactsPath={artifactsDir}",
                        "-o", publishOut,
                    };
                    var proc = await runner("dotnet", pubArgs, tempDir, ct).ConfigureAwait(false);
                    if (proc.ExitCode != 0)
                    {
                        var detail = string.IsNullOrWhiteSpace(proc.Stderr) ? proc.Stdout : proc.Stderr;
                        throw new IcicleError("icicle.build_failed", $"Failed to publish desktop executable: {detail.Trim()}");
                    }

                    var exeName = rid.StartsWith("win", StringComparison.OrdinalIgnoreCase)
                        ? $"{stage.Name}.exe"
                        : stage.Name;
                    var builtExe = Path.Combine(publishOut, exeName);
                    if (!File.Exists(builtExe))
                        throw new IcicleError("icicle.build_failed", $"Expected published executable \"{exeName}\" was not produced.");

                    var destExe = Path.Combine(stage.OutputDir, exeName);
                    File.Copy(builtExe, destExe, overwrite: true);
                    if (!OperatingSystem.IsWindows())
                        SetExecutableBit(destExe);

                    foreach (var lib in nativeLibs)
                        File.Copy(lib.SourcePath, Path.Combine(stage.OutputDir, lib.FileName), overwrite: true);

                    var licenses = FindLicenseFiles(repoRoot);
                    if (licenses.Count > 0)
                    {
                        var licDir = Path.Combine(stage.OutputDir, "LICENSES");
                        Directory.CreateDirectory(licDir);
                        foreach (var lic in licenses)
                            File.Copy(lic.SourcePath, Path.Combine(licDir, lic.FileName), overwrite: true);
                    }

                    return new PublishProjectResult(PublishTarget.Desktop, stage.OutputDir, destExe, bakedAssets);
                }
                finally
                {
                    SafeDeleteDirectory(tempDir);
                }
            },
            ct).ConfigureAwait(false);
    }

    private static async Task<PublishProjectResult> PublishWebAsync(
        PublishProjectOptions options,
        CancellationToken ct)
    {
        var repoRoot = options.RepoRoot ?? FindRepoRoot()
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate the Icicle engine source root (IcicleEngine.slnx).");

        var browserJs = FindWebAsset(repoRoot,
            Path.Combine("src", "Icicle.WebRunner", "wwwroot", "icicle-browser.js"),
            Path.Combine("src", "Icicle.Host.Browser", "wwwroot", "icicle-browser.js"))
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate icicle-browser.js in the repository.");

        var textWasm = FindWebAsset(repoRoot,
            Path.Combine("native", "wasm", "icicle-text.wasm"),
            Path.Combine("src", "Icicle.WebRunner", "wwwroot", "icicle-text.wasm"))
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Cannot locate native/wasm/icicle-text.wasm in the repository.");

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

                    await File.WriteAllTextAsync(
                        Path.Combine(wwwroot, "main.js"),
                        GenerateWebMainJs(),
                        Utf8NoBom,
                        ct).ConfigureAwait(false);
                    File.Copy(browserJs, Path.Combine(wwwroot, "icicle-browser.js"), overwrite: true);
                    File.Copy(textWasm, Path.Combine(wwwroot, "icicle-text.wasm"), overwrite: true);

                    await File.WriteAllTextAsync(
                        csprojPath,
                        GenerateWebCsproj(stage.Name, repoRoot, codeDir, sources, includeImporters: !stage.ShouldBake),
                        Utf8NoBom,
                        ct).ConfigureAwait(false);
                    await File.WriteAllTextAsync(
                        programPath,
                        GenerateWebProgram(gameExpr, stage.Opened.Manifest.AssetsDir, stage.Opened.Manifest.CodeDir, startScene, includeImporters: !stage.ShouldBake),
                        Utf8NoBom,
                        ct).ConfigureAwait(false);

                    // Bake before calling dotnet publish so broken asset refs fail fast.
                    if (!stage.ShouldBake)
                    {
                        throw new IcicleError(
                            IcicleErrorCodes.InvalidInput,
                            "Web publishing requires baked assets (omit --no-bake).");
                    }
                    var bakedAssets = await stage.BakeIntoAsync(stage.OutputDir, ct).ConfigureAwait(false);

                    var artifactsDir = Path.Combine(tempDir, "artifacts");
                    var pubArgs = new[]
                    {
                        "publish",
                        csprojPath,
                        "-c", "Release",
                        "-p:UseArtifactsOutput=true",
                        $"-p:ArtifactsPath={artifactsDir}",
                        "-o", publishOut,
                    };
                    var proc = await runner("dotnet", pubArgs, tempDir, ct).ConfigureAwait(false);
                    if (proc.ExitCode != 0)
                    {
                        var detail = string.IsNullOrWhiteSpace(proc.Stderr) ? proc.Stdout : proc.Stderr;
                        throw new IcicleError("icicle.build_failed", $"Failed to publish web bundle: {detail.Trim()}");
                    }

                    CopyDirectoryRecursive(wwwroot, stage.OutputDir, ct);
                    var publishedWwwroot = Path.Combine(publishOut, "wwwroot");
                    if (Directory.Exists(publishedWwwroot))
                        CopyDirectoryRecursive(publishedWwwroot, stage.OutputDir, ct);

                    File.Copy(
                        Path.Combine(stage.ProjectDir, ProjectManifestCodec.FileName),
                        Path.Combine(stage.OutputDir, ProjectManifestCodec.FileName),
                        overwrite: true);

                    var webLicDir = Path.Combine(repoRoot, "native", "text", "LICENSES");
                    if (Directory.Exists(webLicDir))
                    {
                        var destLicDir = Path.Combine(stage.OutputDir, "LICENSES");
                        Directory.CreateDirectory(destLicDir);
                        foreach (var licPath in Directory.EnumerateFiles(webLicDir))
                            File.Copy(licPath, Path.Combine(destLicDir, Path.GetFileName(licPath)), overwrite: true);
                    }

                    var entryHtml = Path.Combine(stage.OutputDir, "index.html");
                    return new PublishProjectResult(PublishTarget.Web, stage.OutputDir, entryHtml, bakedAssets);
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
            sb.AppendLine($"    <Compile Include=\"{EscapeXml(file)}\" Link=\"game/{EscapeXml(rel)}\" />");
        }
        sb.AppendLine("  </ItemGroup>");
    }

    private static void ValidateBundleName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            name is "." or ".." ||
            name.Contains('/', StringComparison.Ordinal) ||
            name.Contains('\\', StringComparison.Ordinal) ||
            name.Contains("..", StringComparison.Ordinal))
        {
            throw Launch.UsageError($"Invalid bundle name \"{name}\".");
        }
    }

    private static void CopyUnbakedProject(string sourceRoot, string destRoot, CancellationToken ct)
    {
        foreach (var entry in new DirectoryInfo(sourceRoot).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (CopyExcluded.Contains(entry.Name)) continue;
            if (PublishStage.ContainsPath(entry.FullName, destRoot)) continue;
            var target = Path.Combine(destRoot, entry.Name);
            if (entry is DirectoryInfo)
                CopyDirectoryRecursive(entry.FullName, target, ct);
            else if (entry is FileInfo)
                File.Copy(entry.FullName, target, overwrite: true);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        foreach (var entry in new DirectoryInfo(sourceDir).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(destDir, entry.Name);
            if (entry is DirectoryInfo)
                CopyDirectoryRecursive(entry.FullName, target, ct);
            else if (entry is FileInfo)
                File.Copy(entry.FullName, target, overwrite: true);
        }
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

    private static string EscapeXml(string value) => SecurityElement.Escape(value) ?? value;

    private static string EscapeHtml(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    [GeneratedRegex(@"^\s*namespace\s+([A-Za-z_][A-Za-z0-9_.]*)\s*[;{]", RegexOptions.Multiline)]
    private static partial Regex NamespaceRegex();

    [GeneratedRegex(@"\b((?:(?:public|internal|sealed|static|partial|abstract)\s+)*)(?:class|record|struct)\s+([A-Za-z_][A-Za-z0-9_]*)(?:\s*:\s*([^{;]+))?", RegexOptions.Multiline)]
    private static partial Regex TypeDeclRegex();

    [GeneratedRegex(@"\bstatic\s+(?:[A-Za-z0-9_.]*\.)?(?:IPlugin|PluginDefinition)\s+CreatePlugin\s*\(\s*\)")]
    private static partial Regex CreatePluginMethodRegex();

    [GeneratedRegex(@"\bstatic\s+(?:readonly\s+)?(?:[A-Za-z0-9_.]*\.)?(?:IPlugin|PluginDefinition)\s+Default\b")]
    private static partial Regex DefaultMemberRegex();

    [GeneratedRegex(@"(?:^|,|\s)(?:[A-Za-z0-9_.]*\.)?IPlugin(?:\s|,|$)")]
    private static partial Regex ImplementsPluginRegex();
}
