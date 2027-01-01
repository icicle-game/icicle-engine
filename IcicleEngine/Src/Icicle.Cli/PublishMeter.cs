using System.Text.RegularExpressions;
using System.Xml.Linq;
using Icicle.Editor;

namespace Icicle.Cli;

/// <summary>
/// Tells how far a publish is, as one share that never goes back. Each step has its part of the whole, as long as it takes in a first
/// publish, and what can be counted inside a step moves the share through that part.
/// </summary>
internal sealed partial class PublishMeter
{
    private readonly Lock _gate = new();
    private readonly IProgress<PublishProgress>? _report;
    // Where each step starts in the whole, and the end.
    private readonly double[] _starts;
    private PublishProgress _at;
    private string? _main;
    // The part of a browser build that is going on.
    private (double From, double To)? _part;

    // What a browser build says before each long part of its work, and where that part starts and ends in the step.
    private static readonly (string Says, double From, double To)[] BrowserParts =
    [
        ("AOT'ing ", 0.05, 0.16),
        ("Compiling assembly bitcode", 0.16, 0.56),
        ("Linking with emcc", 0.56, 0.73),
        ("Running wasm-opt", 0.73, 1.0),
    ];

    public PublishMeter(IProgress<PublishProgress>? report, PublishTarget target, PublishProfile profile)
    {
        _report = report;
        // Seconds of a first publish of the 3D template, by step.
        double[] parts = (target, profile) switch
        {
            (PublishTarget.Web, _) => [1.5, 0.5, 16, 148, 0.5],
            (PublishTarget.Desktop, PublishProfile.Split) => [1.5, 0.5, 24, 18, 0.5],
            (PublishTarget.Desktop, _) => [1.5, 0.5, 14, 25, 0.5],
            _ => [1.5, 0.5, 0, 0, 0.5],
        };
        _starts = new double[parts.Length + 1];
        for (var i = 0; i < parts.Length; i++) _starts[i + 1] = _starts[i] + parts[i] / parts.Sum();
    }

    /// <param name="total">How many parts the step has; 0 when that is not known.</param>
    public void Begin(PublishStep step, int total = 0)
    {
        lock (_gate)
        {
            _part = null;
            Move(step, 0, total, 0.0);
        }
    }

    /// <summary>So many parts of the step are done. Parts may end on any thread, and be told out of order.</summary>
    public void Part(int done, int total)
    {
        lock (_gate)
        {
            if (done > _at.Done) Move(_at.Step, done, total, (double)done / total);
        }
    }

    /// <summary>Starts a step that <c>dotnet</c> does: it compiles a project with all that it refers to.</summary>
    public void BeginBuild(PublishStep step, string csproj)
    {
        var projects = new HashSet<string>(StringComparer.Ordinal);
        AddProjects(csproj, projects);
        _main = Path.GetFileNameWithoutExtension(csproj);
        Begin(step, projects.Count);
    }

    /// <summary>Reads on from one line that <c>dotnet</c> prints.</summary>
    public void Line(string line)
    {
        lock (_gate)
        {
            if (Compiled().Match(line) is { Success: true } compiled)
            {
                if (_part is null && _at.Done < _at.Total) Move(_at.Step, _at.Done + 1, _at.Total, (_at.Done + 1.0) / _at.Total);
                if (_at.Step == PublishStep.Code && compiled.Groups["name"].Value == _main) Move(PublishStep.Native, 0, 0, 0.0);
            }
            else if (_part is { } part && Numbered().Match(line) is { Success: true } numbered)
            {
                var (done, total) = (int.Parse(numbered.Groups["done"].ValueSpan), int.Parse(numbered.Groups["total"].ValueSpan));
                Move(_at.Step, done, total, part.From + (part.To - part.From) * done / total);
            }
            else if (_at.Step == PublishStep.Native && BrowserParts.FirstOrDefault(p => line.AsSpan().TrimStart().StartsWith(p.Says, StringComparison.Ordinal)) is { Says: not null } next)
            {
                _part = (next.From, next.To);
                Move(_at.Step, 0, 0, next.From);
            }
        }
    }

    private void Move(PublishStep step, int done, int total, double within)
    {
        var (start, end) = (_starts[(int)step], _starts[(int)step + 1]);
        var next = new PublishProgress(step, Math.Max(_at.Share, start + (end - start) * within), done, total);
        if (next == _at) return;
        _at = next;
        _report?.Report(next);
    }

    private static void AddProjects(string csproj, HashSet<string> projects)
    {
        if (!projects.Add(Path.GetFullPath(csproj)) || !File.Exists(csproj)) return;
        foreach (var reference in XDocument.Load(csproj).Descendants("ProjectReference"))
        {
            // What comes from a property is not known here.
            if (reference.Attribute("Include")?.Value is { } include && !include.Contains("$(", StringComparison.Ordinal))
                AddProjects(Path.Combine(Path.GetDirectoryName(csproj)!, include.Replace('\\', Path.DirectorySeparatorChar)), projects);
        }
    }

    [GeneratedRegex(@"^\s*(?<name>\S.*?) -> .+\.dll\s*$", RegexOptions.ExplicitCapture)]
    private static partial Regex Compiled();

    [GeneratedRegex(@"^\s*\[(?<done>\d+)/(?<total>[1-9]\d*)\]", RegexOptions.ExplicitCapture)]
    private static partial Regex Numbered();
}
