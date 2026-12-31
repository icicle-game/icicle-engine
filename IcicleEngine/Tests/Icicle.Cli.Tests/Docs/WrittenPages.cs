using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Host.Native;
using Microsoft.CodeAnalysis;

namespace Icicle.Cli.Tests.Docs;

/// <summary>
/// The pages written by hand. A C# block says in a comment above it where its code runs, <c>&lt;!-- code: Examples/X/Src/Game.cs#region --&gt;</c>,
/// or it is a fragment that compiles by itself, with what a comment <c>&lt;!-- given … --&gt;</c> above it adds.
/// </summary>
internal static partial class WrittenPages
{
    [GeneratedRegex(@"(?:<!-- code: (?<file>[^#\n]+)#(?<region>[^\n]+?) -->\n\n?|<!-- given\n(?<given>.*?)\n-->\n\n?)?(?<fence>```csharp\n(?<code>.*?)```)", RegexOptions.Singleline)]
    private static partial Regex Blocks { get; }

    [GeneratedRegex(@"\]\((?!https?:|mailto:)(?<file>[^)#\s]*)(?:#(?<anchor>[^)\s]+))?\)")]
    private static partial Regex Links { get; }

    [GeneratedRegex(@"(?:\bicicle""?|Icicle\.Cli(?: -c Release)? --) (?<command>[a-z][a-z-]*)(?<rest>[^`\n|#]*)")]
    private static partial Regex Commands { get; }

    /// <summary>The pages an author reads, from the repository root.</summary>
    public static IEnumerable<string> Of(string repository) =>
        Directory.GetFiles(Path.Combine(repository, "docs"), "*.md", SearchOption.AllDirectories)
            .Where(file => Path.GetRelativePath(repository, file).Split('/', '\\')[1] is not ("adr" or "agents" or "benchmarks" or "reference"))
            .Concat(Directory.GetFiles(repository, "*.md"))
            .Select(file => Path.GetRelativePath(repository, file).Replace('\\', '/')).Order(StringComparer.Ordinal);

    /// <summary>The page with every block that names its source filled from there.</summary>
    public static string WithCode(string page, string engineRoot) => Blocks.Replace(page, block => !block.Groups["file"].Success ? block.Value :
        block.Value[..(block.Groups["fence"].Index - block.Index)] + $"```csharp\n{Region(File.ReadAllText(Path.Combine(engineRoot, block.Groups["file"].Value)), block.Groups["region"].Value)}```");

    /// <summary>What does not compile in the blocks that stand for themselves.</summary>
    public static IEnumerable<string> BrokenFragments(string page) => Blocks.Matches(page).Where(static block => !block.Groups["file"].Success).Select(static block =>
    {
        var (given, code) = (block.Groups["given"].Value, block.Groups["code"].Value);
        // Types, members of a class, or statements: whichever it is meant to be compiles.
        string[] readings = [$"{given}\n{code}", $"{given}\npublic static class Fragment\n{{\n{code}\n}}", $"{given}\npublic static class Fragment\n{{\npublic static async System.Threading.Tasks.Task Run(World world)\n{{\nawait System.Threading.Tasks.Task.CompletedTask;\n{code}\n}}\n}}"];
        var errors = readings.Select(Errors).MinBy(static found => found.Count)!;
        return errors.Count == 0 ? null : $"{code.Split('\n')[0]} …\n  {string.Join("\n  ", errors.Take(5))}";
    }).OfType<string>();

    private static List<string> Errors(string code)
    {
        const string Usings = "using System; using System.Linq; using System.Numerics; using Icicle.Animation; using Icicle.Audio; using Icicle.Core; using Icicle.Core.Protocol; using Icicle.Cutscenes; using Icicle.Nature; using Icicle.Net; using Icicle.Particles; using Icicle.Physics; using Icicle.Physics.Jolt; using Icicle.Physics.Nav; using Icicle.Render; using Icicle.Text; using Icicle.UI;\n";
        var folder = Directory.CreateTempSubdirectory("icicle-fragment-").FullName;
        try
        {
            var file = Path.Combine(folder, "Game.cs");
            File.WriteAllText(file, Usings + code);
            return [.. RoslynGameLoader.Compile(new GameSource(folder, file), "Fragment")[^1].GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).Select(static d => d.GetMessage())];
        }
        catch (IcicleError error)
        {
            return [error.Message];
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Links from <paramref name="page"/> to files or headings that are not there.</summary>
    public static IEnumerable<string> BrokenLinks(string repository, string page)
    {
        var from = Path.Combine(repository, page);
        foreach (Match link in Links.Matches(File.ReadAllText(from)))
        {
            var file = link.Groups["file"].Value;
            var target = file.Length == 0 ? from : Path.GetFullPath(file, Path.GetDirectoryName(from)!);
            if (!File.Exists(target) && !Directory.Exists(target)) yield return $"{page}: {link.Value} is not there";
            else if (link.Groups["anchor"] is { Success: true, Value: var anchor } && !Headings(File.ReadAllText(target)).Contains(Uri.UnescapeDataString(anchor))) yield return $"{page}: {link.Value} has no such heading";
        }
    }

    /// <summary>The anchors that GitHub gives the headings of a page.</summary>
    private static HashSet<string> Headings(string page) =>
        [.. page.Split('\n').Where(static line => line.StartsWith('#')).Select(static line => string.Concat(line.TrimStart('#').Trim().ToLowerInvariant().Replace(' ', '-').Where(static c => char.IsLetterOrDigit(c) || c is '-' or '_')))];

    /// <summary>Commands and flags that a page writes and <c>icicle</c> does not have.</summary>
    public static async Task<IReadOnlyList<string>> UnknownCommandsAsync(string page)
    {
        var unknown = new List<string>();
        foreach (Match use in Commands.Matches(page.Replace("\\\n", " ", StringComparison.Ordinal)))
        {
            using var help = new StringWriter();
            var command = use.Groups["command"].Value;
            if (await CliApp.RunAsync([command, "--help"], new CliIo(help, help)) != 0) { unknown.Add($"icicle {command}"); continue; }
            unknown.AddRange(use.Groups["rest"].Value.Split(' ').Where(static word => word.StartsWith("--", StringComparison.Ordinal) && word.Length > 2).Select(static word => word.Split('=', '，', '。', '"', '）', ')')[0])
                .Where(flag => !help.ToString().Contains($"{flag} ", StringComparison.Ordinal) && flag != "--help").Select(flag => $"icicle {command} {flag}"));
        }
        return unknown;
    }

    private static int StepOf(string region) => region.StartsWith("step-", StringComparison.Ordinal) ? region[5] - '0' : 0;

    /// <summary>The code of one region without its indentation. A region inside it that belongs to a later step of a tutorial is left out.</summary>
    public static string Region(string source, string name)
    {
        var lines = Upto(source, StepOf(name) is > 0 and var step ? step : 9, keepDirectives: true).Split('\n');
        var start = Array.FindIndex(lines, line => line.Trim() == $"#region {name}");
        if (start < 0) throw new InvalidDataException($"There is no region \"{name}\".");
        var (depth, end) = (1, start);
        while (depth > 0) depth += lines[++end].Trim() switch { "#endregion" => -1, var line when line.StartsWith("#region ", StringComparison.Ordinal) => 1, _ => 0 };
        var code = lines[(start + 1)..end].Where(static line => !line.TrimStart().StartsWith("#region ", StringComparison.Ordinal) && line.Trim() != "#endregion").ToArray();
        var indent = code.Where(static line => line.Trim().Length > 0).Min(static line => line.Length - line.TrimStart().Length);
        return string.Concat(code.Select(line => (line.Length > indent ? line[indent..] : "") + "\n"));
    }

    /// <summary>The source as it is after step <paramref name="step"/> of the tutorial.</summary>
    public static string Upto(string source, int step, bool keepDirectives = false)
    {
        var kept = new List<string>();
        var inside = new Stack<bool>();
        foreach (var line in source.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.Trim();
            var skipped = inside.TryPeek(out var skips) && skips;
            if (trimmed.StartsWith("#region ", StringComparison.Ordinal))
            {
                inside.Push(skipped || StepOf(trimmed[8..]) > step);
                if (keepDirectives && !inside.Peek()) kept.Add(line);
            }
            else if (trimmed == "#endregion")
            {
                if (!inside.Pop() && keepDirectives) kept.Add(line);
            }
            else if (!skipped) kept.Add(line);
        }
        return string.Join('\n', kept);
    }
}
