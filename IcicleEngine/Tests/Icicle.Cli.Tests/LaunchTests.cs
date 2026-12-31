using Icicle.Cli.Mcp;
using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Cli.Tests;

public sealed class LaunchTests : IDisposable
{
    private readonly string _tempRoot;

    public LaunchTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-cli-launch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task EveryCommandThatStartsAnAppReadsTheAppFlagsAlike()
    {
        string[] appArgs =
        [
            "my-game",
            "--mode", "play",
            "--seed", "7",
            "--scene", "scenes/a.scene",
            "--assets", "data",
            "--executor", "parallel",
            "--threads", "3",
            "--adapter", "hardware",
            "--without", "game.audio",
            "--config", """game={"speed":2}""",
            "--baked",
        ];

        var run = Launch.ParseRun(appArgs).Players[0].Launch;
        var serve = Launch.ParseServe(appArgs).App;
        var desktop = Launch.ParseDesktop(appArgs).App;
        var editor = (await Launch.ParseEditorAsync(appArgs, _tempRoot)).App;
        var editorServe = (await Launch.ParseEditorAsync([.. appArgs, "--serve"], _tempRoot)).App;

        var mcp = McpCli.ParseArgs(appArgs).App!;

        Assert.Equal("my-game", run.GamePath);
        Assert.Equal(AppMode.Play, run.Mode);
        Assert.Equal(7u, run.Seed);
        Assert.Equal("scenes/a.scene", run.ScenePath);
        Assert.Equal("data", run.AssetsDir);
        Assert.Equal(ExecutorMode.Parallel, run.ExecutorMode);
        Assert.Equal(3, run.Threads);
        Assert.Equal(GpuAdapterPreference.Hardware, run.GpuAdapter);
        Assert.Equal(["game.audio"], run.Without);
        Assert.Equal(2, run.Configure!["game"]["speed"]!.GetValue<int>());
        Assert.True(run.Baked);

        foreach (var app in new[] { serve, desktop, editor, editorServe, mcp })
        {
            Assert.Equal("my-game", app.GamePath);
            Assert.Equal(AppMode.Play, app.Mode);
            Assert.Equal(7u, app.Seed);
            Assert.Equal("scenes/a.scene", app.ScenePath);
            Assert.Equal("data", app.AssetsDir);
            Assert.Equal(ExecutorMode.Parallel, app.ExecutorMode);
            Assert.Equal(3, app.Threads);
            Assert.Equal(GpuAdapterPreference.Hardware, app.GpuAdapter);
            Assert.Equal(["game.audio"], app.Without);
            Assert.Equal(2, app.Configure!["game"]["speed"]!.GetValue<int>());
            Assert.True(app.Baked);
        }
    }

    [Fact]
    public void ConfigReachesThePluginAndThreadsPicksParallel()
    {
        var parsed = Launch.ParseRun(["Game.cs", "--config", """game={"k":9}""", "--threads", "4"]).Players[0].Launch;
        Assert.Equal(9, parsed.Configure!["game"]["k"]!.GetValue<int>());
        Assert.Equal(ExecutorMode.Parallel, parsed.ExecutorMode);
        Assert.Equal(4, parsed.Threads);
    }

    [Fact]
    public void RunOwnFlagsParseCorrectly()
    {
        var parsed = Launch.ParseRun([
            "Game.cs",
            "--frames", "12",
            "--dt", "1/4",
            "--shot", "0",
            "--shot", "2:end",
            "--out", "shots",
            "--golden", "gold",
            "--tolerance", "0.1,0.2",
            "--expect-hash", "deadbeef",
            "--hash-every", "3",
            "--draw-every", "9",
            "--sync-test", "7",
            "--save", "end.scene",
            "--read-only",
            "--log", "run.log",
            "--report", "report.json",
        ]);

        var o = Assert.Single(parsed.Players);
        Assert.Equal(12, o.Frames);
        Assert.Equal(0.25, o.Dt);
        Assert.Equal(2, o.Shots!.Count);
        Assert.Equal(0, o.Shots[0].Frame);
        Assert.Null(o.Shots[0].Name);
        Assert.Equal(2, o.Shots[1].Frame);
        Assert.Equal("end", o.Shots[1].Name);
        Assert.Equal("shots", o.OutDir);
        Assert.Equal("gold", o.GoldenDir);
        Assert.Equal(0.1, o.Tolerance!.Threshold);
        Assert.Equal(0.2, o.Tolerance!.Ratio);
        Assert.Equal("deadbeef", o.ExpectHash);
        Assert.Equal(3, o.HashEvery);
        Assert.Equal(9, o.DrawEvery);
        Assert.Equal(7, o.SyncTest);
        Assert.Equal("end.scene", o.SavePath);
        Assert.True(o.ReadOnly);
        Assert.Equal("run.log", parsed.LogFile);
        Assert.Equal("report.json", parsed.ReportFile);
    }

    [Fact]
    public async Task HttpFlagDefaultsAndLoopbackRestrictionMatchContract()
    {
        Assert.Null(Launch.ParseServe(["g"]).Http);
        Assert.Equal(15710, Launch.ParseServe(["g", "--http"]).Http!.Port);
        Assert.Equal("g", Launch.ParseServe(["--http", "g"]).App.GamePath);
        Assert.Equal(80, Launch.ParseDesktop(["g", "--http", "localhost:80"]).Http!.Port);
        Assert.Equal(15710, (await Launch.ParseEditorAsync(["--serve"], _tempRoot)).Http!.Port);
        Assert.Equal(0, (await Launch.ParseEditorAsync([], _tempRoot)).Http!.Port);
        Assert.Null((await Launch.ParseEditorAsync(["--no-http"], _tempRoot)).Http);
        Assert.Null((await Launch.ParseEditorAsync(["--headless"], _tempRoot)).Http);
        Assert.Equal(AppMode.Edit, (await Launch.ParseEditorAsync([], _tempRoot)).App.Mode);
        Assert.Null((await Launch.ParseEditorAsync([], _tempRoot)).App.GamePath);

        Assert.Contains("only this machine", Assert.Throws<IcicleError>(() => Launch.ParseServe(["g", "--http", "0.0.0.0:80"])).Message);
        Assert.Contains("only this machine", Assert.Throws<IcicleError>(() => Launch.ParseDesktop(["g", "--http", "example.com:80"])).Message);
    }

    [Fact]
    public async Task EditorStudioFlagsResolveUserThemesAndValidateRanges()
    {
        var themesDir = Path.Combine(_tempRoot, "editor", "themes");
        Directory.CreateDirectory(themesDir);
        await File.WriteAllTextAsync(Path.Combine(themesDir, "fjord.toml"), "extends = \"basalt\"\n");

        string[] args = ["--theme", "fjord", "--density", "compact", "--locale", "en-XA", "--ui-scale", "2"];
        var windowed = await Launch.ParseEditorAsync(args, _tempRoot);
        var served = await Launch.ParseEditorAsync([.. args, "--serve"], _tempRoot);

        foreach (var s in new[] { windowed.Studio, served.Studio })
        {
            Assert.Equal("fjord", s.Theme);
            Assert.Equal("compact", s.Density);
            Assert.Equal("en-XA", s.Locale);
            Assert.Equal(2.0, s.UiScale);
        }

        var badTheme = await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorAsync(["--theme", "neon"], _tempRoot));
        Assert.Contains("fjord", badTheme.Message);
        var badLocale = await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorAsync(["--locale", "zh"], _tempRoot));
        Assert.Contains("en-US, zh-CN, en-XA", badLocale.Message);
        var badScale = await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorAsync(["--ui-scale", "2.5"], _tempRoot));
        Assert.Contains("[0.75, 2]", badScale.Message);
    }

    [Fact]
    public void WindowFlagsParseCorrectly()
    {
        var parsed = Launch.ParseDesktop([
            "g", "--headless", "--upscaler", "fsr3", "--quality", "balanced",
            "--sharpness", "0.5", "--frames", "3", "--dt", "0.5", "--width", "8", "--height", "4", "--title", "Demo",
        ]);

        Assert.Equal(GpuAdapterPreference.Hardware, parsed.App.GpuAdapter);
        Assert.True(parsed.Window.Headless);
        Assert.Equal("fsr3", parsed.Window.Upscaler);
        Assert.Equal(UpscaleQuality.Balanced, parsed.Window.UpscaleQuality);
        Assert.Equal(0.5, parsed.Window.UpscaleSharpness);
        Assert.Equal(3, parsed.Window.MaxFrames);
        Assert.Equal(0.5, parsed.Window.FixedDt);
        Assert.Equal(8, parsed.Window.Width);
        Assert.Equal(4, parsed.Window.Height);
        Assert.Equal("Demo", parsed.Window.Title);
    }

    [Fact]
    public async Task EditorShotFlagsSupportAllOptionsAndRejectConflicts()
    {
        var shot = await Launch.ParseEditorShotAsync([
            "--demo", "--out", "shots", "--theme", "glacier,basalt",
            "--size", "800x600", "--scale", "1,1.5", "--locale", "all",
            "--state", "default,selected", "--adapter", "hardware", "--hide-stats",
        ], _tempRoot);

        Assert.True(shot.Demo);
        Assert.Null(shot.ProjectDir);
        Assert.Equal("shots", shot.OutDir);
        Assert.Equal(["glacier", "basalt"], shot.Themes);
        Assert.Equal(800, shot.Width);
        Assert.Equal(600, shot.Height);
        Assert.Equal([1.0, 1.5], shot.Scales);
        Assert.Equal(["en-US", "zh-CN", "en-XA"], shot.Locales);
        Assert.Equal(["default", "selected"], shot.States);
        Assert.Equal(GpuAdapterPreference.Hardware, shot.Adapter);
        Assert.True(shot.HideStats);

        Assert.Equal(39, Launch.EditorShotStates.Count);
        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorShotAsync(["--demo"], _tempRoot));
        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorShotAsync(["proj", "--demo", "--out", "o"], _tempRoot));
        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorShotAsync(["--demo", "--out", "o", "--ui-scale", "1", "--scale", "2"], _tempRoot));
        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorShotAsync(["--demo", "--out", "o", "--state", "nope"], _tempRoot));
    }

    [Theory]
    [InlineData(new string[0], "Name the Game")]
    [InlineData(new[] { "g", "h" }, "Unexpected arguments after the Game: h")]
    [InlineData(new[] { "g", "--gpu", "hardware" }, "Unknown option '--gpu'")]
    [InlineData(new[] { "g", "--adapter", "lavapipe" }, "--adapter must be one of software, hardware")]
    [InlineData(new[] { "g", "--frames", "two" }, "--frames")]
    [InlineData(new[] { "g", "--dt", "0" }, "--dt")]
    [InlineData(new[] { "g", "--shot", "end" }, "--shot")]
    [InlineData(new[] { "g", "--tolerance", "1" }, "--tolerance")]
    [InlineData(new[] { "g", "--hash-every", "0" }, "--hash-every")]
    [InlineData(new[] { "g", "--sync-test", "0" }, "--sync-test")]
    [InlineData(new[] { "g", "--players", "9" }, "--players must be from 1 to 8")]
    [InlineData(new[] { "g", "--script", "a.run", "--script", "b.run" }, "Give one --script, or --players with one for each")]
    [InlineData(new[] { "g", "--players", "2", "--save", "a.scene" }, "--save is for a game of one player")]
    [InlineData(new[] { "g", "--threads", "0" }, "--threads")]
    [InlineData(new[] { "g", "--threads", "257" }, "--threads must be from 1 to 256")]
    [InlineData(new[] { "g", "--executor", "./mod.dll#Run" }, "--executor must be one of auto, single, parallel")]
    [InlineData(new[] { "g", "--config", "bad" }, "--config")]
    public void BadRunFlagsThrowInvalidInput(string[] args, string expectedSubstring)
    {
        var ex = Assert.Throws<IcicleError>(() => Launch.ParseRun(args));
        Assert.Equal(IcicleErrorCodes.InvalidInput, ex.Code);
        Assert.Contains(expectedSubstring, ex.Message);
    }

    [Fact]
    public async Task BadServeDesktopAndEditorFlagsThrowInvalidInput()
    {
        Assert.Contains("--stdio", Assert.Throws<IcicleError>(() => Launch.ParseServe(["g", "--stdio", "--http"])).Message);
        Assert.Contains("--theme", Assert.Throws<IcicleError>(() => Launch.ParseServe(["g", "--theme", "basalt"])).Message);
        Assert.Contains("--theme", Assert.Throws<IcicleError>(() => Launch.ParseDesktop(["g", "--theme", "basalt"])).Message);
        Assert.Contains("--upscaler", Assert.Throws<IcicleError>(() => Launch.ParseDesktop(["g", "--upscaler", "unknown-sdk"])).Message);
        Assert.Contains("--quality", Assert.Throws<IcicleError>(() => Launch.ParseDesktop(["g", "--quality", "hyper"])).Message);
        Assert.Contains("[0, 1]", Assert.Throws<IcicleError>(() => Launch.ParseDesktop(["g", "--sharpness", "1.5"])).Message);

        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorAsync(["a", "b"], _tempRoot));
        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorAsync(["--serve", "--headless"], _tempRoot));
        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorAsync(["--serve", "--stdio"], _tempRoot));
        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorAsync(["--http", "--no-http"], _tempRoot));
        await Assert.ThrowsAsync<IcicleError>(() => Launch.ParseEditorAsync(["--density", "loose"], _tempRoot));
    }
}
