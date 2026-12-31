using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Icicle.Architecture.Tests;

public sealed class PackageGraphTests
{
    private static readonly Dictionary<string, string[]> AllowedEdges = new(StringComparer.Ordinal)
    {
        ["Icicle.Core"] = ["Icicle.Generators"],
        ["Icicle.Generators"] = [],
        ["Icicle.Animation"] = ["Icicle.Core", "Icicle.Generators"],
        ["Icicle.Audio"] = ["Icicle.Core", "Icicle.Generators"],
        ["Icicle.Gpu"] = [],
        ["Icicle.Text"] = ["Icicle.Core"],
        ["Icicle.Text.Fonts"] = ["Icicle.Text"],
        ["Icicle.Render"] = ["Icicle.Core", "Icicle.Generators", "Icicle.Gpu", "Icicle.Text"],
        ["Icicle.Particles"] = ["Icicle.Core", "Icicle.Generators", "Icicle.Gpu", "Icicle.Render"],
        ["Icicle.Nature"] = ["Icicle.Core", "Icicle.Generators", "Icicle.Gpu", "Icicle.Physics", "Icicle.Render"],
        ["Icicle.Net"] = ["Icicle.Core", "Icicle.Generators"],
        ["Icicle.Vrm"] = ["Icicle.Core", "Icicle.Animation", "Icicle.Generators", "Icicle.Render"],
        ["Icicle.Cutscenes"] = ["Icicle.Core", "Icicle.Animation", "Icicle.Audio", "Icicle.Generators", "Icicle.Render"],
        ["Icicle.UI"] = ["Icicle.Core", "Icicle.Gpu", "Icicle.Render", "Icicle.Text", "Icicle.Text.Fonts"],
        ["Icicle.Editor"] = ["Icicle.Core", "Icicle.Animation", "Icicle.Generators", "Icicle.Gpu", "Icicle.Text", "Icicle.UI"],
        ["Icicle.Physics"] = ["Icicle.Core", "Icicle.Animation", "Icicle.Audio", "Icicle.Generators"],
        ["Icicle.Physics.Jolt"] = ["Icicle.Core", "Icicle.Physics"],
        ["Icicle.Importers"] = ["Icicle.Core", "Icicle.Animation", "Icicle.Gpu", "Icicle.Render"],
        ["Icicle.WebGpu.Native"] = ["Icicle.Gpu"],
        ["Icicle.Host.Native"] = ["Icicle.Core", "Icicle.Generators", "Icicle.Gpu", "Icicle.Render", "Icicle.WebGpu.Native"],
        ["Icicle.Host.Desktop"] = ["Icicle.Core", "Icicle.Gpu", "Icicle.Host.Native", "Icicle.Render", "Icicle.Text", "Icicle.WebGpu.Native"],
        ["Icicle.Host.Browser"] = ["Icicle.Core", "Icicle.Gpu", "Icicle.Render", "Icicle.Text"],
        ["Icicle.Cli"] =
        [
            "Icicle.Core", "Icicle.Gpu", "Icicle.Render", "Icicle.Animation", "Icicle.Nature", "Icicle.Net", "Icicle.Particles", "Icicle.Vrm", "Icicle.Audio", "Icicle.Cutscenes",
            "Icicle.Physics", "Icicle.Physics.Jolt", "Icicle.Importers", "Icicle.Text", "Icicle.Text.Fonts",
            "Icicle.UI", "Icicle.Editor", "Icicle.Host.Native", "Icicle.Host.Desktop",
        ],
        ["Icicle.WebRunner"] =
        [
            "Icicle.Core", "Icicle.Gpu", "Icicle.Text", "Icicle.Text.Fonts", "Icicle.Render",
            "Icicle.Importers", "Icicle.Animation", "Icicle.Nature", "Icicle.Net", "Icicle.Particles", "Icicle.Vrm", "Icicle.Audio", "Icicle.Cutscenes", "Icicle.Physics", "Icicle.Physics.Jolt", "Icicle.UI", "Icicle.Host.Browser",
        ],
    };

    private static readonly Regex EditorModuleFileRegex = new(
        @"(^|[/\\])(Editor[A-Z]|Dock\.|PieSession\.|EditorWidgets\.)",
        RegexOptions.Compiled);

    private static readonly Regex ByNameRegex = new(
        @"\bparamsMap\b|\bSystemParam\.\w+|\bQueryTerm\.\w+|\bRowCursor\b|\bComponentSchema\.Create\b|\bctx\.(Query|MessagesReader|MessagesWriter)\(""|\bctx\.Resource<\w+>\(""|\.(GetField|SetField)\b|\.Init\(\(""",
        RegexOptions.CultureInvariant);

    private static readonly Regex DocRefInCommentRegex = new(
        @"\b(ADR-\d{4}|Fixes\s+#\d+|issue_\d+_|See\s+docs/)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PascalCaseSegmentRegex = new(
        @"^[A-Z][A-Za-z0-9]*(\.[A-Z][A-Za-z0-9]*)*$",
        RegexOptions.Compiled);

    /// <summary>A field picked by name, to take its place in a row or the words it is masked with.</summary>
    private static readonly Regex NamedFieldLayoutRegex = new(
        @"GetField\(\s*""[^""]*""\s*\)\s*\.\s*(WordOffset|Field\s*\.\s*Mask)\b",
        RegexOptions.Compiled);

    private static readonly Regex FieldLayoutRegex = new(@"\.\s*(WordOffset|Field\s*\.\s*Mask)\b", RegexOptions.Compiled);

    /// <summary>Loops that a benchmark showed to be slower with a typed column field.</summary>
    private static readonly string[] MeasuredRowLoops =
    [
        "Src/Icicle.Core/Ecs/CoreComponents.cs", // the Transform row
        "Src/Icicle.Core/Spatial/Transform.cs", // Transform propagation
        "Src/Icicle.Animation/AnimationSlots.cs", // the slots of Animation Players and Layers
    ];

    private static readonly HashSet<string> ExcludedToolDirectories = new(StringComparer.Ordinal)
    {
        "bin",
        "obj",
        ".icicle",
        ".vscode",
        "_deps",
        "TestResults",
        "wwwroot", // Documented Microsoft.NET.Sdk.WebAssembly default web root.
    };

    private static readonly string[] LegacyRootImplementationDirs =
    [
        "src",
        "tests",
        "templates",
        "examples",
        "native",
        "scripts",
    ];

    [Theory]
    [InlineData("jolt", "Jolt", "libicicle_jolt.so", true)]
    [InlineData("text", "Text", "libicicle_text.so", false)]
    public async Task BuildNativeFailsAndDropsStaleLibraryWhenTargetProducesNothing(
        string target, string nativeDir, string libFile, bool hasCMakeLists)
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("icicle-buildnative-").FullName;
        try
        {
            if (hasCMakeLists)
                WriteCMakeLists(root, nativeDir, producedFile: null);
            var stale = Path.Combine(root, "Native", "Build", libFile);
            Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
            File.WriteAllText(stale, "stale");

            var (exitCode, output) = await RunBuildNativeAsync(root, target, unameOverride: null);

            Assert.True(exitCode != 0, $"BuildNative.sh {target} exited 0\n{output}");
            Assert.False(File.Exists(stale), $"stale {libFile} survived a build that produced nothing");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, "libicicle_jolt.so", "libicicle_jolt.so")]
    [InlineData("MINGW64_NT-10.0-19045", "libicicle_jolt.dll", "icicle_jolt.dll")]
    public async Task BuildNativeCopiesTheLibraryUnderTheNameTheLoaderExpects(
        string? unameOverride, string producedFile, string loaderFile)
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("icicle-buildnative-").FullName;
        try
        {
            WriteCMakeLists(root, "Jolt", producedFile);

            var (exitCode, output) = await RunBuildNativeAsync(root, "jolt", unameOverride);

            Assert.True(exitCode == 0, $"BuildNative.sh jolt exited {exitCode}\n{output}");
            Assert.True(File.Exists(Path.Combine(root, "Native", "Build", loaderFile)), $"{loaderFile} was not copied\n{output}");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteCMakeLists(string root, string nativeDir, string? producedFile)
    {
        var dir = Path.Combine(root, "Native", nativeDir);
        Directory.CreateDirectory(dir);
        var body = "cmake_minimum_required(VERSION 3.16)\nproject(fake NONE)\n";
        if (producedFile is not null)
            body += $"add_custom_target(fake ALL COMMAND ${{CMAKE_COMMAND}} -E touch ${{CMAKE_BINARY_DIR}}/{producedFile})\n";
        File.WriteAllText(Path.Combine(dir, "CMakeLists.txt"), body);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task<(int ExitCode, string Output)> RunBuildNativeAsync(string root, string target, string? unameOverride)
    {
        Directory.CreateDirectory(Path.Combine(root, "Scripts"));
        var script = Path.Combine(root, "Scripts", "BuildNative.sh");
        File.Copy(Path.Combine(FindRepoRoot(), "Scripts", "BuildNative.sh"), script, overwrite: true);
        var psi = new System.Diagnostics.ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(target);
        if (unameOverride is not null)
        {
            var bin = Path.Combine(root, "FakeBin");
            Directory.CreateDirectory(bin);
            var uname = Path.Combine(bin, "uname");
            File.WriteAllText(uname, $"#!/bin/sh\necho {unameOverride}\n");
            File.SetUnixFileMode(uname, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            psi.Environment["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        }
        using var process = System.Diagnostics.Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, $"{await stdout}\n{stderr}");
    }

    internal static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate IcicleEngine.slnx from test output directory.");
    }

    private static (string[] ProjectRefs, string[] PackageRefs) ReadRefs(string csprojPath)
    {
        var doc = XDocument.Load(csprojPath);
        var projectRefs = doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrEmpty(v))
            .Select(v => Path.GetFileNameWithoutExtension(v!))
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();
        var packageRefs = doc.Descendants("PackageReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrEmpty(v))
            .Select(v => v!)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();
        return (projectRefs, packageRefs);
    }

    [Fact]
    public void EverySrcProjectHasMatchingDirectoryNameAndAllowedEdgeRow()
    {
        var srcDir = Path.Combine(FindRepoRoot(), "Src");
        var dirs = Directory.GetDirectories(srcDir).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        var problems = new List<string>();

        foreach (var dir in dirs)
        {
            if (dir is null) continue;
            // Git leaves the build output of a project that is gone.
            if (Directory.EnumerateFileSystemEntries(Path.Combine(srcDir, dir)).All(static path => Path.GetFileName(path) is "bin" or "obj")) continue;
            var expectedCsproj = Path.Combine(srcDir, dir, $"{dir}.csproj");
            if (!File.Exists(expectedCsproj))
                problems.Add($"Src/{dir} is missing {dir}.csproj");
            if (!AllowedEdges.ContainsKey(dir))
                problems.Add($"Src/{dir} has no row in AllowedEdges");
        }

        Assert.Empty(problems);
    }

    [Fact]
    public void ProjectsReferenceOnlyAllowedInternalProjects()
    {
        var srcDir = Path.Combine(FindRepoRoot(), "Src");
        var problems = new List<string>();

        foreach (var (project, allowed) in AllowedEdges)
        {
            var csproj = Path.Combine(srcDir, project, $"{project}.csproj");
            if (!File.Exists(csproj))
            {
                problems.Add($"Missing expected project {project}");
                continue;
            }
            var (projRefs, _) = ReadRefs(csproj);
            foreach (var dep in projRefs)
            {
                if (!allowed.Contains(dep, StringComparer.Ordinal))
                    problems.Add($"{project} -> {dep} is not allowed");
            }
        }

        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("Icicle.Core")]
    [InlineData("Icicle.Gpu")]
    [InlineData("Icicle.Animation")]
    [InlineData("Icicle.Nature")]
    [InlineData("Icicle.Net")]
    [InlineData("Icicle.Particles")]
    [InlineData("Icicle.Vrm")]
    [InlineData("Icicle.Audio")]
    [InlineData("Icicle.Cutscenes")]
    [InlineData("Icicle.Text")]
    [InlineData("Icicle.Text.Fonts")]
    [InlineData("Icicle.Render")]
    [InlineData("Icicle.UI")]
    [InlineData("Icicle.Editor")]
    [InlineData("Icicle.Physics")]
    [InlineData("Icicle.Physics.Jolt")]
    [InlineData("Icicle.Importers")]
    [InlineData("Icicle.WebGpu.Native")]
    [InlineData("Icicle.Host.Desktop")]
    [InlineData("Icicle.Host.Browser")]
    public void CoreAndEnginePackagesHaveZeroThirdPartyPackageDependencies(string project)
    {
        var csproj = Path.Combine(FindRepoRoot(), "Src", project, $"{project}.csproj");
        var (_, pkgRefs) = ReadRefs(csproj);
        Assert.Empty(pkgRefs);
    }

    [Fact]
    public void UiProjectContainsNoEditorModulesOrReferences()
    {
        var uiDir = Path.Combine(FindRepoRoot(), "Src", "Icicle.UI");
        var problems = new List<string>();
        foreach (var file in Directory.EnumerateFiles(uiDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(uiDir, file);
            if (rel.StartsWith("bin", StringComparison.Ordinal) || rel.StartsWith("obj", StringComparison.Ordinal))
                continue;
            if (EditorModuleFileRegex.IsMatch(rel))
                problems.Add($"Src/Icicle.UI/{rel} appears to be an Editor module");
            var text = File.ReadAllText(file);
            if (text.Contains("Icicle.Editor", StringComparison.Ordinal))
                problems.Add($"Src/Icicle.UI/{rel} references Icicle.Editor");
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void EditorProjectDoesNotReferenceRenderDirectly()
    {
        var csproj = Path.Combine(FindRepoRoot(), "Src", "Icicle.Editor", "Icicle.Editor.csproj");
        var (projRefs, _) = ReadRefs(csproj);
        Assert.DoesNotContain("Icicle.Render", projRefs);

        var editorDir = Path.Combine(FindRepoRoot(), "Src", "Icicle.Editor");
        var problems = new List<string>();
        foreach (var file in EnumerateCSharpFiles(editorDir))
        {
            if (File.ReadAllText(file).Contains("Icicle.Render", StringComparison.Ordinal))
                problems.Add($"{Path.GetRelativePath(FindRepoRoot(), file)} references Icicle.Render");
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void CSharpSourcesUseLibraryImportAndZeroReflectionJson()
    {
        var root = FindRepoRoot();
        var problems = new List<string>();
        foreach (var top in new[] { "Src", "Tests", "Templates", "Examples" })
        {
            foreach (var file in EnumerateCSharpFiles(Path.Combine(root, top)))
            {
                var rel = Path.GetRelativePath(root, file);
                if (rel.EndsWith("PackageGraphTests.cs", StringComparison.Ordinal))
                    continue;
                var text = File.ReadAllText(file);
                if (text.Contains("[DllImport", StringComparison.Ordinal))
                    problems.Add($"{rel} uses forbidden [DllImport] instead of [LibraryImport]");
                if (text.Contains("JsonSerializer.", StringComparison.Ordinal))
                    problems.Add($"{rel} uses reflection JsonSerializer instead of Utf8JsonWriter/JsonNode");
            }
        }
        Assert.Empty(problems);
    }

    internal static IEnumerable<string> EnumerateCSharpFiles(string rootDir)
    {
        if (!Directory.Exists(rootDir)) yield break;
        foreach (var file in Directory.EnumerateFiles(rootDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(rootDir, file);
            if (rel.StartsWith($"bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                rel.StartsWith($"obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                continue;
            yield return file;
        }
    }

    [Fact]
    public void CSharpSourcesDoNotCiteAdrIssueOrDocNumbers()
    {
        var root = FindRepoRoot();
        var problems = new List<string>();
        foreach (var top in new[] { "Src", "Tests", "Templates", "Examples", "Native" })
        {
            var baseDir = Path.Combine(root, top);
            foreach (var file in EnumerateCSharpFiles(baseDir))
            {
                var rel = Path.GetRelativePath(root, file);
                if (rel.EndsWith("PackageGraphTests.cs", StringComparison.Ordinal))
                    continue;
                var text = File.ReadAllText(file);
                var m = DocRefInCommentRegex.Match(text);
                if (m.Success)
                    problems.Add($"{rel} contains forbidden reference token '{m.Value}'");
            }
        }
        Assert.Empty(problems);
    }

    /// <summary>
    /// Asking for things by name is how the Scene codec, the Editor and the kernel work with types they do not know. A Game
    /// knows its types, so what authors copy from names them.
    /// </summary>
    [Fact]
    public void TemplatesAndExamplesNameTypesNotWords()
    {
        var root = FindRepoRoot();
        var problems = new List<string>();
        foreach (var file in new[] { "Templates", "Examples" }.SelectMany(top => EnumerateCSharpFiles(Path.Combine(root, top))))
            foreach (Match use in ByNameRegex.Matches(File.ReadAllText(file)))
                problems.Add($"{Path.GetRelativePath(root, file)} asks by name: {use.Value}");
        Assert.Empty(problems);
    }

    /// <summary>
    /// A column holds a field XORed with its default. Only Core, the row readers the Generators write, and Animation,
    /// which blends whichever field a clip names, may know that: everything else names a field once, as a typed column field.
    /// </summary>
    [Fact]
    public void OnlyCoreAndAnimationKnowWhereAFieldSitsInARowAndHowItIsMasked()
    {
        var root = FindRepoRoot();
        var problems = new List<string>();
        foreach (var file in new[] { "Src", "Templates", "Examples" }.SelectMany(top => EnumerateCSharpFiles(Path.Combine(root, top))))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.StartsWith("Src/Icicle.Generators/", StringComparison.Ordinal) || MeasuredRowLoops.Contains(rel)) continue;
            var anyField = rel.StartsWith("Src/Icicle.Core/", StringComparison.Ordinal) || rel.StartsWith("Src/Icicle.Animation/", StringComparison.Ordinal);
            var layout = anyField ? NamedFieldLayoutRegex : FieldLayoutRegex;
            var uses = layout.Count(File.ReadAllText(file));
            if (uses > 0) problems.Add($"{rel} works out the place or the mask of a field {uses} times; use ComponentSchema.Column<T>");
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void OnlyAuditedThirdPartyPackagesAreAllowedAcrossSrcProjects()
    {
        var approved = new HashSet<string>(StringComparer.Ordinal)
        {
            "Microsoft.CodeAnalysis.CSharp",
        };
        var srcDir = Path.Combine(FindRepoRoot(), "Src");
        var problems = new List<string>();
        foreach (var project in AllowedEdges.Keys)
        {
            var (_, pkgRefs) = ReadRefs(Path.Combine(srcDir, project, $"{project}.csproj"));
            foreach (var pkg in pkgRefs)
            {
                if (!approved.Contains(pkg))
                    problems.Add($"{project} references unaudited package '{pkg}'");
            }
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void NativeDirectoryContainsOnlyStrictlyNecessarySubsystems()
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "WebGpu", "Desktop", "Text", "Jolt", "Wasm", "Build" };
        var nativeDir = Path.Combine(FindRepoRoot(), "Native");
        var dirs = Directory.GetDirectories(nativeDir).Select(Path.GetFileName).Where(n => n is not null);
        var unexpected = dirs.Where(d => !allowed.Contains(d!)).ToArray();
        Assert.Empty(unexpected);
    }

    [Fact]
    public void SolutionHasOnlyOneDesktopExecutableAsWinExe()
    {
        var srcDir = Path.Combine(FindRepoRoot(), "Src");
        var executables = new List<(string Project, string OutputType)>();
        foreach (var project in AllowedEdges.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            if (project == "Icicle.WebRunner") continue;
            var doc = XDocument.Load(Path.Combine(srcDir, project, $"{project}.csproj"));
            var outputType = doc.Descendants("OutputType").Select(static e => e.Value.Trim()).FirstOrDefault();
            if (!string.IsNullOrEmpty(outputType) && !string.Equals(outputType, "Library", StringComparison.OrdinalIgnoreCase))
                executables.Add((project, outputType));
        }

        Assert.Equal([("Icicle.Cli", "WinExe")], executables);
    }

    [Fact]
    public void SolutionContainsAllLibraryAndExeProjectsExceptWasmRunner()
    {
        var slnx = File.ReadAllText(Path.Combine(FindRepoRoot(), "IcicleEngine.slnx"));
        foreach (var project in AllowedEdges.Keys)
        {
            if (project == "Icicle.WebRunner") continue;
            Assert.Contains($"Src/{project}/{project}.csproj", slnx, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EngineImplementationLivesUnderIcicleEngineWithoutLegacyRootDirectories()
    {
        var engineRoot = FindRepoRoot();
        Assert.Equal("IcicleEngine", Path.GetFileName(engineRoot));

        var outerRoot = Directory.GetParent(engineRoot)?.FullName;
        Assert.NotNull(outerRoot);

        var problems = new List<string>();
        foreach (var legacy in LegacyRootImplementationDirs)
        {
            if (Directory.Exists(Path.Combine(outerRoot!, legacy)))
                problems.Add($"Legacy implementation directory '{legacy}/' remains at repository root");
        }
        if (File.Exists(Path.Combine(outerRoot!, "IcicleEngine.slnx")))
            problems.Add("Legacy IcicleEngine.slnx remains at repository root");

        Assert.Empty(problems);
    }

    [Fact]
    public void EngineDirectoriesCSharpFilesAndShellScriptsUsePascalCase()
    {
        var engineRoot = FindRepoRoot();
        var problems = new List<string>();
        CheckNamingTree(engineRoot, engineRoot, problems);
        Assert.Empty(problems);
    }

    private static void CheckNamingTree(
        string engineRoot,
        string dir,
        List<string> problems)
    {
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var ext = Path.GetExtension(file);
            if (!string.Equals(ext, ".cs", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(ext, ".sh", StringComparison.OrdinalIgnoreCase))
                continue;

            var stem = Path.GetFileNameWithoutExtension(file);
            if (!PascalCaseSegmentRegex.IsMatch(stem))
                problems.Add($"{Path.GetRelativePath(engineRoot, file)} is not PascalCase");
        }

        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(sub);
            if (ExcludedToolDirectories.Contains(name))
                continue;

            if (!PascalCaseSegmentRegex.IsMatch(name))
                problems.Add($"{Path.GetRelativePath(engineRoot, sub)}/ is not PascalCase");

            if (string.Equals(name, "Build", StringComparison.Ordinal))
                continue;

            CheckNamingTree(engineRoot, sub, problems);
        }
    }
}
