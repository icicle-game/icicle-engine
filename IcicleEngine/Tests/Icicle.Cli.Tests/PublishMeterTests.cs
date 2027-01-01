using Icicle.Editor;
using CliPublishTarget = Icicle.Cli.PublishTarget;

namespace Icicle.Cli.Tests;

public sealed class PublishMeterTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("icicle-meter-").FullName;
    private readonly List<PublishProgress> _told = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Listener(List<PublishProgress> told) : IProgress<PublishProgress>
    {
        public void Report(PublishProgress value)
        {
            lock (told) told.Add(value);
        }
    }

    private PublishMeter Meter(CliPublishTarget target, PublishProfile profile = PublishProfile.Aot) => new(new Listener(_told), target, profile);

    // game refers to Engine and Base, and Engine to Base.
    private string Project()
    {
        void Write(string name, params string[] references) => File.WriteAllText(
            Path.Combine(_root, name + ".csproj"),
            $"<Project><ItemGroup>{string.Concat(references.Select(static r => $"<ProjectReference Include=\"{r}\" />"))}</ItemGroup></Project>");
        Write("Base");
        Write("Engine", "Base.csproj", "$(Elsewhere)/Other.csproj");
        Write("game", "Engine.csproj", "./Base.csproj");
        return Path.Combine(_root, "game.csproj");
    }

    private void GoesOn()
    {
        Assert.Equal(_told.Select(static p => p.Share).Order(), _told.Select(static p => p.Share));
        Assert.InRange(_told[^1].Share, 0.0, 1.0);
    }

    [Fact]
    public void ABuildCountsTheProjectsThatDotnetHasCompiled()
    {
        var meter = Meter(CliPublishTarget.Desktop);
        meter.BeginBuild(PublishStep.Code, Project());
        foreach (var line in new[]
        {
            "  Determining projects to restore...",
            "  Restored /src/Engine.csproj (in 81 ms).",
            "  Base -> /cache/bin/Base/release/Base.dll",
            "  Engine -> /cache/bin/Engine/release/Engine.dll",
        })
            meter.Line(line);
        Assert.Equal((PublishStep.Code, 2, 3), (_told[^1].Step, _told[^1].Done, _told[^1].Total));
        meter.Line("  game -> /cache/bin/game/release_linux-x64/game.dll");
        Assert.Equal((PublishStep.Native, 0, 0), (_told[^1].Step, _told[^1].Done, _told[^1].Total));
        meter.Line("  Generating native code");
        meter.Line("  game -> /tmp/out/");
        meter.Begin(PublishStep.Bundle);
        GoesOn();
    }

    [Fact]
    public void ABrowserBuildGoesOnThroughEachToolThatCountsFromTheStart()
    {
        var meter = Meter(CliPublishTarget.Web);
        meter.BeginBuild(PublishStep.Code, Project());
        meter.Line("  game -> /cache/bin/game/release/game.dll");
        meter.Line("  Optimizing assemblies for size. This process might take a while.");
        meter.Line("  Base -> /cache/bin/Base/release/Base.dll");
        var before = _told[^1].Share;
        meter.Line("  AOT'ing 2 assemblies");
        meter.Line("  [1/2] Base.dll -> Base.dll.bc");
        Assert.Equal((PublishStep.Native, 1, 2), (_told[^1].Step, _told[^1].Done, _told[^1].Total));
        meter.Line("  [2/2] game.dll -> game.dll.bc");
        var generated = _told[^1].Share;
        meter.Line("  Compiling assembly bitcode files with -O2 ...");
        meter.Line("  [1/2] Base.dll.bc -> Base.dll.o [took 3.10s]");
        Assert.True(before < generated && generated < _told[^1].Share);
        meter.Line("  Linking with emcc with -O2. This may take a while ...");
        Assert.Equal(0, _told[^1].Total);
        GoesOn();
    }

    [Fact]
    public void FilesThatAreImportedSideBySideNeverTakeItBack()
    {
        var meter = Meter(CliPublishTarget.Android);
        meter.Begin(PublishStep.Content);
        Parallel.For(0, 200, i => meter.Part(i + 1, 200));
        Assert.Equal((200, 200), (_told[^1].Done, _told[^1].Total));
        meter.Part(7, 200);
        Assert.Equal(200, _told[^1].Done);
        GoesOn();
    }

    [Fact]
    public void TheLineOfATerminalIsCoveredWhenThePublishEnds()
    {
        Assert.Equal("[#######-----------------------]  25%  Compiling 3/12  1:05", PublishBar.Line(new PublishProgress(PublishStep.Code, 0.25, 3, 12), TimeSpan.FromSeconds(65)));
        var terminal = new StringWriter();
        using (var bar = new PublishBar(terminal))
        {
            bar.Report(new PublishProgress(PublishStep.Bundle, 1.0));
            SpinWait.SpinUntil(() => terminal.ToString().Contains("100%", StringComparison.Ordinal), 5000);
        }
        var drawn = terminal.ToString().Split('\r');
        Assert.Contains(drawn, static line => line.StartsWith("[##############################] 100%  Bundling", StringComparison.Ordinal));
        Assert.Equal("", drawn[^1]);
        Assert.Equal("", drawn[^2].Trim());
    }
}
