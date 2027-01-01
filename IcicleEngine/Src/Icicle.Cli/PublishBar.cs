using System.Diagnostics;
using Icicle.Editor;

namespace Icicle.Cli;

/// <summary>The line of a terminal that tells how far a publish is, and for how long it has been going. It is gone when the publish ends.</summary>
internal sealed class PublishBar : IProgress<PublishProgress>, IDisposable
{
    private const int Cells = 30;

    private readonly Lock _gate = new();
    private readonly TextWriter _terminal;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Timer _timer;
    private PublishProgress _at;
    private string _shown = "";
    private bool _ended;

    public PublishBar(TextWriter terminal)
    {
        _terminal = terminal;
        // What is told in between is drawn with the next tick, and the time goes on when nothing is told.
        _timer = new Timer(_ => Draw(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(200));
    }

    public void Report(PublishProgress value)
    {
        lock (_gate) _at = value;
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            if (!_ended) Show("");
            _ended = true;
            _terminal.Write('\r');
            _terminal.Flush();
        }
    }

    private void Draw()
    {
        lock (_gate)
        {
            if (!_ended) Show(Line(_at, Stopwatch.GetElapsedTime(_started)));
        }
    }

    // Spaces cover what is left of a longer line.
    private void Show(string line)
    {
        if (line == _shown) return;
        _terminal.Write('\r' + line.PadRight(_shown.Length));
        _terminal.Flush();
        _shown = line;
    }

    internal static string Line(PublishProgress at, TimeSpan elapsed)
    {
        var full = (int)(at.Share * Cells);
        var step = at.Step switch
        {
            PublishStep.Check => "Checking the project",
            PublishStep.Content => "Importing assets",
            PublishStep.Code => "Compiling",
            PublishStep.Native => "Generating native code",
            _ => "Bundling",
        };
        var parts = at.Total > 0 ? $" {at.Done}/{at.Total}" : "";
        return $"[{new string('#', full)}{new string('-', Cells - full)}] {(int)(at.Share * 100.0),3}%  {step}{parts}  {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }
}
