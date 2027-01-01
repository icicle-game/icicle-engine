using System.IO.Compression;
using System.Text;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;
using Icicle.Render;

namespace Icicle.Hosts.Tests;

[Collection(NativeWindowCollection.Name)]
public sealed class CrashRecordingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"icicle-crash-{Guid.NewGuid():N}");
    private readonly string _storageId = Guid.NewGuid().ToString("N");
    private readonly string _crash;

    public CrashRecordingTests()
    {
        Directory.CreateDirectory(_root);
        _crash = Path.Combine(DesktopAppHost.ProjectStorage(_storageId).Root, "crash");
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        DesktopNativeAddon.Load().SetEnv("ICICLE_GLFW_PLATFORM", "null");
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _root, Path.GetDirectoryName(_crash)! })
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private sealed class NoAmmoException() : InvalidOperationException("the player is called Rosalind");

    /// <summary>A game that throws in the Step <paramref name="failsAt"/>, or in none.</summary>
    private static PluginDefinition Game(int failsAt = 0, Action<int, SystemContext>? each = null, Func<PluginContext, CancellationToken, ValueTask>? start = null)
    {
        var step = 0;
        return new("test.game", requires: [HostInputPlugin.Instance], register: [
            SystemDefinition.Define("test.count", ctx =>
            {
                step++;
                each?.Invoke(step, ctx);
                if (step == failsAt) throw new NoAmmoException();
            }, on: CoreSchedules.Update, paramsMap: new() { ["world"] = SystemParam.World(), ["log"] = SystemParam.Log() }),
        ], start: start is null ? null : (ctx, _, cancel) => start(ctx, cancel));
    }

    private async Task<string> BundleAsync()
    {
        var bundle = await PublishedGameTests.WriteBundleAsync(Path.Combine(_root, "bundle"));
        await File.WriteAllTextAsync(Path.Combine(bundle, ProjectManifestCodec.FileName), TestProject.Manifest(startScene: "sc00000001", storageId: _storageId));
        return bundle;
    }

    private static Task<int> RunAsync(string bundle, Func<IPlugin> game, string[] flags, string? build = "test aot 7", EnginePlugins? engine = null) =>
        PublishedDesktopGame.RunAsync(bundle, ["--headless", "--adapter", "software", .. flags], "Demo", game, engine ?? EnginePlugins.None, baked: true, build);

    private string[] Kept() => Directory.Exists(_crash) ? [.. Directory.GetFiles(_crash).Order(StringComparer.Ordinal)] : [];

    private static string Text(string file)
    {
        using var unpacked = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
        return new StreamReader(unpacked, Encoding.UTF8).ReadToEnd();
    }

    [Fact]
    public async Task AGameThatFailsKeepsARecordingWhichTheSameGameFailsAgainWith()
    {
        var bundle = await BundleAsync();

        Assert.Equal(1, await RunAsync(bundle, () => Game(failsAt: 5), ["--frames", "20"]));

        var file = Assert.Single(Kept());
        var recording = RunScriptCodec.Read(Text(file)).Recording!;
        Assert.Equal(5, recording.Deltas.Count);
        Assert.Equal("test aot 7", recording.Build);
        Assert.Equal((5, typeof(NoAmmoException).FullName), (recording.Failure!.Step, recording.Failure.Exception));
        Assert.Equal("ICICLE-STEP-4", recording.Failure.Code);
        Assert.Contains(recording.Failure.Stack, method => method.Contains(nameof(CrashRecordingTests), StringComparison.Ordinal));

        var steps = 0;
        Assert.Equal(0, await RunAsync(bundle, () => Game(failsAt: 5, (step, _) => steps = step), ["--replay", file]));
        Assert.Equal(5, steps);
        // A replay keeps none of its own.
        Assert.Equal([file], Kept());
    }

    [Fact]
    public async Task AGameThatStartedAgainIsRecordedFromThatStartOn()
    {
        var bundle = await BundleAsync();
        PluginDefinition Round()
        {
            IHost host = null!;
            StartData begins = null!;
            return Game(each: (step, ctx) =>
            {
                if (step == 3 && begins.Data.IsEmpty) _ = host.StartAgainAsync(new StartData(9, new byte[] { 5 }));
                if (step == 4 && !begins.Data.IsEmpty) throw new NoAmmoException();
            }, start: (ctx, _) =>
            {
                (host, begins) = (ctx.Host, ctx.World.Resource<StartData>());
                return default;
            });
        }

        // It ends by its failure, which is in the second App.
        Assert.Equal(1, await RunAsync(bundle, Round, []));

        var file = Assert.Single(Kept());
        var recording = RunScriptCodec.Read(Text(file)).Recording!;
        Assert.Equal((9u, "05", 4, 4), (recording.Seed, Convert.ToHexString(recording.Data.Span), recording.Deltas.Count, recording.Failure!.Step));
        Assert.Equal(0, await RunAsync(bundle, Round, ["--replay", file]));
    }

    /// <summary>What a run writes to stderr, and its exit code.</summary>
    private static async Task<(int Code, string Said)> HearAsync(Func<Task<int>> run)
    {
        var (before, heard) = (Console.Error, new StringWriter());
        Console.SetError(TextWriter.Synchronized(heard));
        try { return (await run(), heard.ToString()); }
        finally { Console.SetError(before); }
    }

    [Fact]
    public async Task AGameThatEndsWellKeepsNoRecording()
    {
        var bundle = await BundleAsync();
        var during = 0;

        Assert.Equal(0, await RunAsync(bundle, () => Game(each: (_, _) => during = Kept().Length), ["--frames", "5"]));

        Assert.Equal(1, during);
        Assert.Empty(Kept());
    }

    /// <summary>As when the graphics card is gone for good: a replay could not fail in the same way.</summary>
    [Fact]
    public async Task AGameThatIsEndedByNoStepAndNoExceptionKeepsNoRecording()
    {
        var launch = new AppLaunchInputs { GamePlugin = Game(), GpuAdapter = GpuAdapterPreference.Software };
        var crash = new CrashRecording(_crash, new("test aot 7", "", _root), launch);
        await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions { App = launch, WatchCode = false, Window = new DesktopWindowOptions { Width = 160, Height = 100, Headless = true } },
            MaxFrames = 2,
            OnStarted = crash.BeginAsync,
        });
        Assert.Single(Kept());

        Assert.Null(await crash.KeepAsync("ICICLE-STEP-2", null));
        Assert.Empty(Kept());
    }

    [Fact]
    public async Task AGamePublishedWithoutCrashRecordingsKeepsNoneAndPlaysNone()
    {
        var bundle = await BundleAsync();

        Assert.Equal(1, await RunAsync(bundle, () => Game(failsAt: 3), ["--frames", "5"], build: null));
        Assert.False(Directory.Exists(_crash));
        Assert.Equal(2, await RunAsync(bundle, () => Game(), ["--replay", "any.run.gz"], build: null));
    }

    [Fact]
    public async Task TheNewestThreeAreKeptAndThatOfACopyThatStillRuns()
    {
        var bundle = await BundleAsync();
        Directory.CreateDirectory(_crash);
        using var running = new FileStream(Path.Combine(_crash, "1.run.gz"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await File.WriteAllTextAsync(Path.Combine(_crash, "mine.run.gz"), "put there by the player");

        for (var run = 0; run < 5; run++)
            Assert.Equal(1, await RunAsync(bundle, () => Game(failsAt: 2), ["--frames", "5"]));

        Assert.Equal(["1.run.gz", "4.run.gz", "5.run.gz", "6.run.gz", "mine.run.gz"], Kept().Select(Path.GetFileName));
    }
    [Fact]
    public async Task ARecordingOfAnotherBuildOrOfOtherPacksIsRefused()
    {
        var bundle = await BundleAsync();
        await RunAsync(bundle, () => Game(failsAt: 2), ["--frames", "5"]);
        var file = Assert.Single(Kept());

        var (code, said) = await HearAsync(() => RunAsync(bundle, () => Game(failsAt: 2), ["--replay", file], build: "test aot 8"));
        Assert.Equal(2, code);
        Assert.Contains("another build, test aot 7 with the packs 1:", said);
        Assert.Contains("This one is test aot 8 with the packs 1:", said);

        await ContentPackStore.WritePackAtomicAsync(Path.Combine(bundle, AssetManifest.ContentDirName, "patch-2.icpak"), new ContentPackWriteRequest
        {
            BuildTimestamp = 2,
            Assets = new Dictionary<string, byte[]> { ["Assets/Empty.scene"] = "format = \"icicle.scene@1\"\nid = \"sc00000002\"\n"u8.ToArray() },
            Ids = new Dictionary<string, string> { ["Assets/Empty.scene"] = "sc00000002" },
        });
        (code, said) = await HearAsync(() => RunAsync(bundle, () => Game(failsAt: 2), ["--replay", file]));
        Assert.Equal(2, code);
        Assert.Matches("This one is test aot 7 with the packs 1:[0-9a-f]{8} 2:[0-9a-f]{8}", said);
    }

    [Theory]
    [InlineData("format = \"icicle.run@1\"\n[[steps]]\nframe = 1\ncall = \"world.save\"\n", "is not a recording of a published game")]
    [InlineData("nonsense", "Invalid Run Script")]
    [InlineData(null, "Cannot read")]
    public async Task WhatIsNoRecordingIsRefused(string? text, string why)
    {
        var bundle = await BundleAsync();
        var file = Path.Combine(_root, "x.run");
        if (text is not null) await File.WriteAllTextAsync(file, text);

        var (code, said) = await HearAsync(() => RunAsync(bundle, () => Game(), ["--replay", file]));

        Assert.Equal(2, code);
        Assert.Contains(why, said);
    }

    [Fact]
    public async Task AReplaySaysWhereTheRunWentAnotherWay()
    {
        var bundle = await BundleAsync();
        await RunAsync(bundle, () => Game(failsAt: 130), ["--frames", "200"]);
        var file = Assert.Single(Kept());

        // World Hashes are of Steps 60 and 120.
        var (code, said) = await HearAsync(() => RunAsync(bundle, () => Game(each: (step, ctx) => { if (step == 70) ctx.World.Spawn(); }), ["--replay", file]));

        Assert.Equal(1, code);
        Assert.Contains("The run had gone another way by Step 120.", said);
        Assert.Contains($"The game did not fail in 130 Steps. The recording ends with {typeof(NoAmmoException).FullName} at Step 130.", said);
    }

    [Fact]
    public async Task AReplayNamesTheSavesItIsWithoutAndLeavesThoseOfThePlayerAlone()
    {
        var bundle = await BundleAsync();
        var saves = DesktopAppHost.ProjectStorage(_storageId);
        await saves.SetAsync("best", "41");
        string? read = null;
        PluginDefinition Saver() => Game(failsAt: 2, start: async (ctx, cancel) =>
        {
            var storage = ctx.World.Resource<HostStorage>();
            await storage.SetAsync("lives", "3", cancel);
            Assert.Equal("3", await storage.GetAsync("lives", cancel));
            read = await storage.GetAsync("best", cancel);
            await storage.SetAsync("best", "42", cancel);
        });
        await RunAsync(bundle, Saver, ["--frames", "5"]);
        Assert.Equal("41", read);
        await saves.SetAsync("best", "43");

        var (code, said) = await HearAsync(() => RunAsync(bundle, Saver, ["--replay", Assert.Single(Kept())]));

        Assert.Equal(0, code);
        Assert.Null(read);
        Assert.Contains("The game reads the save \"best\" of the player, which a recording does not hold", said);
        Assert.DoesNotContain("lives", said);
        Assert.Equal("43", await saves.GetAsync("best"));
    }

    [Fact]
    public async Task AGameThatDoesNotStartKeepsWhatItThrew()
    {
        var bundle = await BundleAsync();
        static PluginDefinition Broken() => new("test.broken", startSync: static (_, _) => throw new NoAmmoException());

        Assert.Equal(1, await RunAsync(bundle, Broken, []));

        var file = Assert.Single(Kept());
        var recording = RunScriptCodec.Read(Text(file)).Recording!;
        Assert.Equal(("ICICLE-START", 0, typeof(NoAmmoException).FullName), (recording.Failure!.Code, recording.Failure.Step, recording.Failure.Exception));
        Assert.Equal(0, await RunAsync(bundle, Broken, ["--replay", file]));
    }

    [Fact]
    public async Task AReplayHasTheSizeOfTheRecording()
    {
        var bundle = await BundleAsync();
        var seen = new List<string>();
        var draws = new EnginePlugins([RenderPlugins.Default], []);
        PluginDefinition Looks()
        {
            IPresentationTarget? main = null;
            return Game(failsAt: 3, (_, _) => seen.Add($"{main!.Width}x{main.Height}"), (ctx, _) =>
            {
                main = ((IRenderHost)ctx.Host).PresentationTargets!["main"];
                return default;
            });
        }
        await RunAsync(bundle, Looks, ["--frames", "5", "--width", "640", "--height", "360"], engine: draws);
        var file = Assert.Single(Kept());
        seen.Clear();

        Assert.Equal(0, await RunAsync(bundle, Looks, ["--replay", file], engine: draws));

        Assert.Equal(["640x360", "640x360", "640x360"], seen);
    }
    [Fact]
    public async Task ARecordingHoldsNothingOfThePlayer()
    {
        var bundle = await BundleAsync();
        static PluginDefinition Typed() => Game(failsAt: 5, (step, ctx) =>
        {
            if (step != 2) return;
            ctx.Logger.Info("Hedwig joined");
            ctx.World.Resource<HostStorage>().Write("slot-of-Ottilie", "gold 7319");
            // As if the player had pressed and typed it.
            ctx.World.Resource<InputFrameStore>().Queue([
                new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w"),
                new KeyInputEvent("main", KeyPhase.Down, "Semicolon", "ö"),
                new TextInputEvent("main", "ö"),
                new ImeInputEvent("main", ImePhase.Update, "冰川"),
                new DropInputEvent("main", 1, 2, ["/media/Friedhelm/letter.txt"]),
            ]);
        });

        await RunAsync(bundle, Typed, ["--frames", "9", "--title", "Ludmilla", "--scene", Path.Combine(bundle, "Assets", "Empty.scene")]);

        var file = Assert.Single(Kept());
        var text = Text(file);
        Assert.Equal("Assets/Empty.scene", RunScriptCodec.Read(text).Recording!.Scene);
        // The keys are there by their place on the keyboard.
        Assert.Contains("KeyW", text);
        Assert.Contains("Semicolon", text);
        Assert.Equal(3, RunScriptCodec.Read(text).Recording!.Omitted);
        Assert.All(
            [
                "\"w\"", "ö", "冰", "Friedhelm", "Hedwig", "Ottilie", "7319", "Rosalind", "Ludmilla",
                Environment.UserName, Environment.MachineName, _root, _storageId, Path.GetTempPath(), AppContext.BaseDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"{DateTime.UtcNow.Year}-",
            ],
            secret => Assert.DoesNotContain(secret, text, StringComparison.Ordinal));
        Assert.Equal(0, await RunAsync(bundle, Typed, ["--replay", file]));
    }
    [Fact]
    public async Task IcicleRunPlaysTheRecordingAndSaysThatItCanComeOutDifferent()
    {
        var bundle = await BundleAsync();
        await RunAsync(bundle, () => Game(failsAt: 130), ["--frames", "200"]);
        var file = Assert.Single(Kept());
        Task<RunResult> PlayAsync(Func<PluginDefinition> game) => HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs { GamePath = bundle, GameFactory = _ => game() },
            ScriptPath = file,
            HashEvery = 50,
        });

        var same = await PlayAsync(() => Game(failsAt: 130));
        Assert.Equal((3, 129), (same.ExitCode, same.Frames));
        Assert.Equal(
            [
                "The recording is of the published build test aot 7: this run can come out different.",
                $"The game failed with {typeof(NoAmmoException).FullName} at Step 130, as in the recording.",
            ], same.Notes);
        Assert.Contains("as in the recording", HeadlessRunner.RunResultToJson(same).ToJsonString());

        using var interrupt = new CancellationTokenSource();
        var broken = await HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs { GamePath = bundle, GameFactory = _ => Game(each: (step, _) => { if (step == 40) interrupt.Cancel(); }) },
            ScriptPath = file,
        }, interrupt.Token);
        Assert.Equal((130, "icicle.interrupted"), (broken.ExitCode, Assert.Single(broken.Errors).Kind));
        Assert.Equal(["The recording is of the published build test aot 7: this run can come out different."], broken.Notes);

        var other = await PlayAsync(() => Game(each: (step, ctx) => { if (step == 70) ctx.World.Spawn(); }));
        Assert.Contains("The run had gone another way by Step 120.", other.Notes!);
        Assert.Equal(130, other.Frames);

        // Both have left the recording by Step 120, and are played again up to where they part.
        var third = await PlayAsync(() => Game(each: (step, ctx) => { if (step is 70 or 124) ctx.World.Spawn(); }));
        var parted = await HeadlessRunner.DiffRunsAsync(other, third);
        Assert.Equal(124, parted.Frame);
        Assert.NotEmpty(parted.Differences!);
        var ended = await HeadlessRunner.DiffRunsAsync(same, await PlayAsync(() => Game()));
        Assert.Equal((130, "The first run ended at frame 129 and failed, the second at frame 130."), (ended.Frame, ended.Note));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordingFromAPlayerCanOnlyPressKeys(bool ofAPublishedGame)
    {
        var bundle = await BundleAsync();
        var file = Path.Combine(_root, "1.run.gz");
        var machine = ofAPublishedGame ? "[recording.machine]\nsystem = \"\"\nprocessor = \"\"\ngraphics = \"\"\nexecutor = \"single\"\nthreads = 1\n" : "";
        await using (var into = new GZipStream(File.Create(file), CompressionMode.Compress))
        {
            into.Write(Encoding.UTF8.GetBytes(
                $"format = \"icicle.run@1\"\n[[steps]]\nframe = 0\ncall = \"world.save_scene\"\n[recording]\nseed = 0\nscene = \"\"\nbuild = \"\"\ncontent = \"\"\n{machine}[[recording.parts]]\ndeltas = [0.0]\n"));
        }

        var run = await HeadlessRunner.RunHeadlessAsync(new RunOptions { Launch = new AppLaunchInputs { GamePath = bundle, GamePlugin = Game() }, ScriptPath = file });

        Assert.Equal(2, run.ExitCode);
        Assert.Contains(ofAPublishedGame ? "calls world.save_scene" : "is not a recording of a published game", Assert.Single(run.Errors).Message);
    }
    [Fact]
    public async Task ARunRecordedOnRequestHoldsTheStepThatFailed()
    {
        var bundle = await BundleAsync();
        var file = Path.Combine(_root, "attempt.run");
        AppLaunchInputs Launch() => new() { GamePath = bundle, GamePlugin = Game(failsAt: 4) };

        var played = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            Host = new DesktopAppHostOptions { App = Launch(), Window = new DesktopWindowOptions { Headless = true }, WatchCode = false },
            RecordPath = file,
            StopOnFailure = true,
            MaxFrames = 9,
        });
        Assert.Equal("ICICLE-STEP-3", played.FailureCode);
        Assert.Equal(4, RunScriptCodec.Read(await File.ReadAllTextAsync(file)).Recording!.Deltas.Count);

        var again = await HeadlessRunner.RunHeadlessAsync(new RunOptions { Launch = Launch(), ScriptPath = file });
        Assert.Equal((3, 3), (again.ExitCode, again.Frames));
        Assert.Contains("Rosalind", Assert.Single(again.Errors).Message);
    }
}
