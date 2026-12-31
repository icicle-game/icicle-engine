using System.Security;
using System.Text;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>Failure reason returned by <see cref="ProjectTemplateCopier"/>.</summary>
public enum CopyProjectTemplateFailureReason
{
    None,
    BadTemplate,
    NotEmpty,
}

/// <summary>Outcome of copying a Project Template into a target directory.</summary>
public sealed record CopyProjectTemplateResult
{
    private CopyProjectTemplateResult(
        bool isOk,
        string? directory,
        CopyProjectTemplateFailureReason failureReason,
        IReadOnlyList<string> available)
    {
        IsOk = isOk;
        Directory = directory;
        FailureReason = failureReason;
        Available = available;
    }

    public bool IsOk { get; }
    public string? Directory { get; }
    public CopyProjectTemplateFailureReason FailureReason { get; }
    public IReadOnlyList<string> Available { get; }

    public static CopyProjectTemplateResult Ok(string directory) =>
        new(true, directory, CopyProjectTemplateFailureReason.None, []);

    public static CopyProjectTemplateResult BadTemplate(IReadOnlyList<string> available) =>
        new(false, null, CopyProjectTemplateFailureReason.BadTemplate, available);

    public static CopyProjectTemplateResult NotEmpty() =>
        new(false, null, CopyProjectTemplateFailureReason.NotEmpty, []);
}

/// <summary>
/// Discovers and copies Project Templates across prioritized root directories, filtering build/tooling
/// outputs and turning monorepo examples into standalone Projects.
/// </summary>
public static class ProjectTemplateCopier
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.Ordinal)
    {
        ".icicle",
        "dist",
        "release",
        "node_modules",
        "bin",
        "obj",
        "Golden",
        "__golden__",
    };

    private static readonly HashSet<string> MonorepoOnlyTopLevel = new(StringComparer.Ordinal)
    {
        "package.json",
        "vite.config.ts",
        "tsconfig.json",
        "tsconfig.workspace.json",
        "scripts",
        "__golden__",
        ".tsbuild",
    };

    private const string GitAttributesContent =
        "# The engine's files are TOML. Two branches that each give a file its id conflict instead of merging\n" +
        "# to two ids in one file.\n" +
        "project.icicle text eol=lf linguist-language=TOML\n" +
        "*.scene text eol=lf linguist-language=TOML\n" +
        "*.material text eol=lf linguist-language=TOML\n" +
        "*.vfx text eol=lf linguist-language=TOML\n" +
        "*.anim text eol=lf linguist-language=TOML\n" +
        "*.animgraph text eol=lf linguist-language=TOML\n" +
        "*.cutscene text eol=lf linguist-language=TOML\n" +
        "*.tilemap text eol=lf linguist-language=TOML\n" +
        "*.tileset text eol=lf linguist-language=TOML\n" +
        "*.locale text eol=lf linguist-language=TOML\n" +
        "*.logic text eol=lf linguist-language=TOML\n" +
        "*.statetree text eol=lf linguist-language=TOML\n" +
        "*.terrain text eol=lf linguist-language=TOML\n" +
        "*.plants text eol=lf linguist-language=TOML\n" +
        "*.run text eol=lf linguist-language=TOML\n" +
        "*.import text eol=lf linguist-language=TOML -merge\n" +
        "*.uid text eol=lf linguist-language=TOML -merge\n";

    private const string GitIgnoreContent =
        ".icicle/\n" +
        "bin/\n" +
        "obj/\n" +
        "dist/\n" +
        "release/\n";

    private const string VsCodeSettingsContent =
        "{\n" +
        "  \"files.associations\": {\n" +
        "    \"project.icicle\": \"toml\",\n" +
        "    \"*.scene\": \"toml\",\n" +
        "    \"*.material\": \"toml\",\n" +
        "    \"*.vfx\": \"toml\",\n" +
        "    \"*.anim\": \"toml\",\n" +
        "    \"*.animgraph\": \"toml\",\n" +
        "    \"*.cutscene\": \"toml\",\n" +
        "    \"*.tilemap\": \"toml\",\n" +
        "    \"*.tileset\": \"toml\",\n" +
        "    \"*.locale\": \"toml\",\n" +
        "    \"*.logic\": \"toml\",\n" +
        "    \"*.statetree\": \"toml\",\n" +
        "    \"*.terrain\": \"toml\",\n" +
        "    \"*.plants\": \"toml\",\n" +
        "    \"*.run\": \"toml\",\n" +
        "    \"*.import\": \"toml\",\n" +
        "    \"*.uid\": \"toml\"\n" +
        "  }\n" +
        "}\n";

    /// <summary>The modules a Game writes against.</summary>
    private static readonly string[] GameModules =
    [
        "Icicle.Core", "Icicle.Gpu", "Icicle.Render", "Icicle.Animation", "Icicle.Audio", "Icicle.Cutscenes", "Icicle.Nature", "Icicle.Net", "Icicle.Particles", "Icicle.Physics", "Icicle.Physics.Jolt", "Icicle.Text",
        "Icicle.UI", "Icicle.Vrm",
    ];

    private static string AgentsContent(string name, string? documents) => $$"""
        # {{name}}

        A game made with Icicle Engine: C# on .NET 11, entities with components, systems that run in every step.

        - `project.icicle`: the start scene and the optional plugins. A table such as `[plugins."icicle.audio"]` turns one on, and its keys are the options.
        - `Src/Game.cs`: components, systems, and `CreatePlugin`, whose `register` list names all of them.
        - `Assets/`: scenes, pictures, models and sounds. Files refer to each other by a 10-character id that stands in the file itself or in the `.import` or `.uid` file beside it. Move both together.

        Check a change with:

        ```bash
        icicle run . --frames 60 --shot 60:look   # no window; prints errors and the world hash, and puts a picture into .icicle/out
        icicle run . --script checks.run          # sends input and checks what happens, when the project has such a script
        icicle ids . --check                      # finds missing and doubled ids
        icicle schema .                           # every component, resource and message with its fields, as JSON
        ```

        `icicle mcp .` serves the same to an agent as tools: look at the running game, change it, take pictures. `icicle <command> --help` lists the flags.

        """.ReplaceLineEndings("\n") + (documents is null ? "" : $"\nDocumentation: `{documents.Replace('\\', '/')}`\n");

    /// <summary>Lists sorted Project Template names under <paramref name="root"/>.</summary>
    public static IReadOnlyList<string> ListProjectTemplates(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        return ListProjectTemplates([root]);
    }

    /// <summary>
    /// Lists sorted Project Template names across <paramref name="roots"/> (earlier roots take
    /// precedence), skipping directories that contain <c>package.json</c> or a <c>*.csproj</c>
    /// without <c>project.icicle</c>.
    /// </summary>
    public static IReadOnlyList<string> ListProjectTemplates(IReadOnlyList<string> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var (sources, _) = ResolveTemplateSources(roots);
        return SortedKeys(sources);
    }

    /// <summary>
    /// Resolves a template slug or case-insensitive directory alias (for example <c>PhysicsPile</c> or
    /// <c>Template3D</c>) to its canonical template slug, or <see langword="null"/> when unknown.
    /// </summary>
    public static string? ResolveTemplateSlug(IReadOnlyList<string> roots, string template)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(template);
        var (sources, aliases) = ResolveTemplateSources(roots);
        if (!aliases.TryGetValue(template, out var dir))
            return null;
        foreach (var (slug, path) in sources)
        {
            if (string.Equals(path, dir, StringComparison.Ordinal))
                return slug;
        }
        return null;
    }

    /// <summary>Copies Project Template <paramref name="template"/> from <paramref name="root"/> into <paramref name="targetDir"/>.</summary>
    public static Task<CopyProjectTemplateResult> CopyProjectTemplateAsync(
        string root,
        string template,
        string targetDir,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        return CopyProjectTemplateAsync([root], template, targetDir, cancellationToken);
    }

    /// <summary>
    /// Copies Project Template <paramref name="template"/> from prioritized <paramref name="roots"/>
    /// into <paramref name="targetDir"/>, rejecting unknown/escaping names and non-empty destinations.
    /// Monorepo examples (containing <c>package.json</c> or <c>*.csproj</c>) are stripped to standalone
    /// Projects and populated with <c>.gitattributes</c>, <c>.gitignore</c>, and <c>.vscode/settings.json</c>.
    /// </summary>
    public static async Task<CopyProjectTemplateResult> CopyProjectTemplateAsync(
        IReadOnlyList<string> roots,
        string template,
        string targetDir,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrEmpty(targetDir);
        cancellationToken.ThrowIfCancellationRequested();

        var (sources, aliases) = ResolveTemplateSources(roots);
        if (!aliases.TryGetValue(template, out var source))
            return CopyProjectTemplateResult.BadTemplate(SortedKeys(sources));

        var dest = Path.GetFullPath(targetDir);
        if (File.Exists(dest) || (Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any()))
            return CopyProjectTemplateResult.NotEmpty();

        var hasCsproj = HasTopLevelCsproj(source);
        var stripMonorepo = File.Exists(Path.Combine(source, "package.json")) || hasCsproj;

        Directory.CreateDirectory(dest);
        CopyDirectoryFiltered(source, dest, isRootLevel: true, stripMonorepo, cancellationToken);

        var projectFile = Path.Combine(dest, ProjectManifestCodec.FileName);
        if (File.Exists(projectFile))
        {
            var text = await File.ReadAllTextAsync(projectFile, cancellationToken).ConfigureAwait(false);
            if (text.Contains(ProjectManifest.CurrentFormat, StringComparison.Ordinal))
            {
                var manifest = ProjectManifestCodec.FromToml(text);
                await WriteStandaloneFileAsync(dest, ProjectManifestCodec.FileName,
                    ProjectManifestCodec.ToToml(manifest with { StorageId = Guid.NewGuid().ToString("N") }), cancellationToken).ConfigureAwait(false);
            }
        }

        if (stripMonorepo)
        {
            await WriteStandaloneFileAsync(dest, ".gitattributes", GitAttributesContent, cancellationToken).ConfigureAwait(false);
            await WriteStandaloneFileAsync(dest, ".gitignore", GitIgnoreContent, cancellationToken).ConfigureAwait(false);
            await WriteStandaloneFileAsync(dest, Path.Combine(".vscode", "settings.json"), VsCodeSettingsContent, cancellationToken).ConfigureAwait(false);
        }

        if (hasCsproj)
        {
            var projectName = SanitizeProjectFileName(Path.GetFileName(dest));
            var engineRoot = FindEngineRoot(source);
            await WriteStandaloneFileAsync(dest, $"{projectName}.csproj", BuildStandaloneCsproj(engineRoot), cancellationToken).ConfigureAwait(false);
            var documents = engineRoot is null ? null : Path.GetFullPath(Path.Combine(engineRoot, "..", "docs", "README.md"));
            await WriteStandaloneFileAsync(dest, "AGENTS.md", AgentsContent(projectName, File.Exists(documents) ? documents : null), cancellationToken).ConfigureAwait(false);
        }

        return CopyProjectTemplateResult.Ok(dest);
    }

    private static string SanitizeProjectFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Game";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (Array.IndexOf(invalid, ch) < 0 && ch is not ('<' or '>' or '&' or '"' or '\''))
                sb.Append(ch);
        }
        var trimmed = sb.ToString().Trim(' ', '.');
        return trimmed.Length > 0 ? trimmed : "Game";
    }

    private static string BuildStandaloneCsproj(string? repoRoot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
        sb.AppendLine(GameCompileSettings.MsBuildProperties);
        sb.AppendLine("    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>");
        if (repoRoot is not null)
        {
            var escapedRoot = SecurityElement.Escape(repoRoot.Replace('\\', '/').TrimEnd('/') + "/") ?? string.Empty;
            sb.AppendLine($"    <IcicleEngineRoot Condition=\"'$(IcicleEngineRoot)' == ''\">{escapedRoot}</IcicleEngineRoot>");
        }
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        sb.AppendLine("    <Compile Include=\"Src/**/*.cs\" />");
        sb.AppendLine("  </ItemGroup>");

        if (repoRoot is not null)
        {
            // For the code editor alone: Icicle compiles a Game with every module, whatever stands here.
            sb.AppendLine("  <ItemGroup Condition=\"Exists('$(IcicleEngineRoot)Src/Icicle.Core/Icicle.Core.csproj')\">");
            foreach (var module in GameModules)
                sb.AppendLine($"    <ProjectReference Include=\"$(IcicleEngineRoot)Src/{module}/{module}.csproj\" />");
            sb.AppendLine("    <ProjectReference Include=\"$(IcicleEngineRoot)Src/Icicle.Generators/Icicle.Generators.csproj\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" />");
            sb.AppendLine("  </ItemGroup>");
        }

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static string? FindEngineRoot(string startDir)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(startDir));
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Src", "Icicle.Core", "Icicle.Core.csproj")))
                return dir.FullName;
        }
        return null;
    }

    private static (Dictionary<string, string> Sources, Dictionary<string, string> Aliases) ResolveTemplateSources(IReadOnlyList<string> roots)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;

            IEnumerable<string> subdirs;
            try
            {
                subdirs = Directory.EnumerateDirectories(root).OrderBy(static d => d, StringComparer.Ordinal);
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var dir in subdirs)
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name))
                    continue;
                var slug = ToTemplateSlug(name);
                if (sources.ContainsKey(slug) || !IsTemplateDir(dir))
                    continue;
                sources.Add(slug, dir);
                aliases.TryAdd(slug, dir);
                aliases.TryAdd(name, dir);
            }
        }

        return (sources, aliases);
    }

    private static string ToTemplateSlug(string name)
    {
        var span = name.AsSpan();
        if (span.StartsWith("Template", StringComparison.Ordinal) &&
            span.Length > 8 &&
            char.IsAsciiDigit(span[8]))
        {
            span = span[8..];
        }

        var sb = new StringBuilder(span.Length + 4);
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (char.IsAsciiLetterUpper(c))
            {
                if (i > 0 && (char.IsAsciiLetterLower(span[i - 1]) ||
                    (char.IsAsciiLetterUpper(span[i - 1]) && i + 1 < span.Length && char.IsAsciiLetterLower(span[i + 1]))))
                {
                    sb.Append('-');
                }
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool IsTemplateDir(string dir) =>
        (!File.Exists(Path.Combine(dir, "package.json")) && !HasTopLevelCsproj(dir)) ||
        File.Exists(Path.Combine(dir, ProjectManifestCodec.FileName));

    private static bool HasTopLevelCsproj(string dir) =>
        Directory.EnumerateFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly).Any();

    private static string[] SortedKeys(Dictionary<string, string> map)
    {
        var keys = new string[map.Count];
        map.Keys.CopyTo(keys, 0);
        Array.Sort(keys, StringComparer.Ordinal);
        return keys;
    }

    private static void CopyDirectoryFiltered(
        string sourceDir,
        string destDir,
        bool isRootLevel,
        bool stripMonorepo,
        CancellationToken cancellationToken)
    {
        foreach (var entry in new DirectoryInfo(sourceDir).EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.Name;
            if (ExcludedDirectories.Contains(name))
                continue;
            if (isRootLevel && stripMonorepo && IsMonorepoOnlyEntry(name, entry is FileInfo))
                continue;

            var targetPath = Path.Combine(destDir, name);
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(targetPath);
                CopyDirectoryFiltered(entry.FullName, targetPath, isRootLevel: false, stripMonorepo, cancellationToken);
            }
            else if (entry is FileInfo)
            {
                File.Copy(entry.FullName, targetPath, overwrite: false);
            }
        }
    }

    private static bool IsMonorepoOnlyEntry(string name, bool isFile) =>
        MonorepoOnlyTopLevel.Contains(name) ||
        (isFile && name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));

    private static async Task WriteStandaloneFileAsync(
        string destRoot,
        string relativePath,
        string content,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.Combine(destRoot, relativePath);
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        await File.WriteAllTextAsync(fullPath, content, Utf8NoBom, cancellationToken).ConfigureAwait(false);
    }
}
