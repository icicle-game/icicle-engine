using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;

namespace Icicle.Host.Desktop;

/// <summary>The entry of a published desktop Game, AOT or split: checks its flags, then runs its bundle in a native window.</summary>
public static class PublishedDesktopGame
{
    private static readonly FlagSpec Replay = new("replay", "Plays the recording of a failed game again; with --headless as fast as it can", "<file>");

    /// <summary>The flags of a published desktop Game: the launch flags and the window flags of <c>icicle desktop</c>.</summary>
    public static IReadOnlyList<FlagSpec> Flags { get; } = [.. PublishedGame.Flags, .. LaunchFlags.Window, Replay];

    /// <summary>
    /// Runs the Game whose bundle is this executable's folder. Returns 0 when it closes or prints its help; 2 for an unknown
    /// flag, a bad value or a recording it cannot play, after writing the problem to stderr; otherwise the code
    /// <see cref="DesktopDriver.ReportFailure"/> gives for a failed start or Step, or for a replay 1 when it came to another end.
    /// </summary>
    /// <param name="game">Creates the Game linked into the executable; <see langword="null"/> loads it from the Content Packs.</param>
    /// <param name="engine">The engine Plugins the bundle links: those of every Game, and the Optional ones its Project turned on.</param>
    /// <param name="baked"><see langword="false"/> for a bundle published without baking.</param>
    /// <param name="build">Names this build in the recording that is kept when the Game fails; <see langword="null"/> keeps none.</param>
    /// <param name="splash">Whether the window shows the logo and the name of the engine until the Game has loaded; not for a run of a tool or a replay.</param>
    public static Task<int> RunAsync(string[] args, string title, Func<IPlugin>? game, EnginePlugins engine, bool baked = true, string? build = null, bool splash = true) =>
        RunAsync(AppContext.BaseDirectory, args, title, game, engine, baked, build, splash);

    internal static async Task<int> RunAsync(string bundleDir, string[] args, string title, Func<IPlugin>? game,
        EnginePlugins engine, bool baked, string? build = null, bool splash = true)
    {
        var known = build is null ? [.. Flags.Where(static flag => flag != Replay)] : Flags;
        if (CliFlagParser.HasHelpFlag(args))
        {
            Console.WriteLine($"{title}\n{CliFlagParser.FormatUsage(known)}");
            return 0;
        }

        WindowLaunch window;
        PublishedGameFlags flags;
        string? recording;
        try
        {
            var bag = CliFlagParser.ParseArgs(args, known);
            if (bag.Positionals.Count > 0)
                throw CliFlagParser.UsageError($"Unexpected arguments: {string.Join(' ', bag.Positionals)}.");
            window = LaunchFlags.ParseWindow(bag);
            flags = PublishedGameFlags.Parse(bag);
            recording = bag.GetString("replay");
        }
        catch (IcicleError e)
        {
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine(CliFlagParser.FormatUsage(known));
            return 2;
        }

        try
        {
            var identity = build is null ? null : PublishedBuild.Of(build, bundleDir);
            RunScript? replay = null;
            if (recording is not null)
            {
                try
                {
                    replay = await PublishedReplay.ReadAsync(recording, identity!).ConfigureAwait(false);
                }
                catch (IcicleError e)
                {
                    Console.Error.WriteLine(e.Message);
                    return 2;
                }
            }
            return await RunGameAsync(bundleDir, args, window.Title ?? title, game, engine, baked, window, flags, identity, replay,
                splash && !window.Headless && window.MaxFrames is null && window.FixedDt is null).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception)
        {
            return DesktopDriver.ReportFailure(args);
        }
    }

    private static async Task<int> RunGameAsync(string bundleDir, string[] args, string title, Func<IPlugin>? game,
        EnginePlugins engine, bool baked, WindowLaunch window, PublishedGameFlags flags, PublishedBuild? build, RunScript? replay, bool splash)
    {
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            using var sigTerm = OperatingSystem.IsWindows()
                ? null
                : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    cts.Cancel();
                });
            if (replay?.Recording is { Machine: { } machine } recorded)
            {
                flags = flags with
                {
                    Scene = recorded.Scene.Length == 0 ? null : recorded.Scene,
                    Ecs = flags.Ecs ?? machine.Executor switch
                    {
                        "single" => new(ExecutorMode.Single),
                        "parallel" => new(ExecutorMode.Parallel, machine.Threads),
                        _ => new(),
                    },
                };
            }
            using var published = await PublishedGame.OpenAsync(new PublishedGameOptions
            {
                BundleDir = bundleDir,
                Game = game,
                Engine = engine,
                Flags = flags,
                Baked = baked,
                SettingsDir = bundleDir,
                PlayerStorage = DesktopAppHost.ProjectStorage,
            }, cts.Token).ConfigureAwait(false);
            var host = new DesktopAppHostOptions
            {
                App = published.Launch with { Start = replay?.Recording!.Start },
                FixedDt = window.FixedDt,
                Upscaler = window.Upscaler ?? "auto",
                WatchCode = false,
                SplashScreen = splash && replay is null,
                Window = new DesktopWindowOptions
                {
                    Title = title,
                    Width = window.Width ?? 1280,
                    Height = window.Height ?? 720,
                    Headless = window.Headless,
                },
            };
            if (replay is not null) return await PublishedReplay.RunAsync(host, replay, cts.Token).ConfigureAwait(false);

            var crash = build is null ? null
                : new CrashRecording(Path.Combine(DesktopAppHost.ProjectStorage(published.StorageId).Root, "crash"), build, published.Launch);
            string code = DesktopDriver.StartFailed;
            Exception? thrown = null;
            try
            {
                var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
                {
                    StopOnFailure = true,
                    MaxFrames = window.MaxFrames,
                    UpscaleQuality = window.UpscaleQuality,
                    UpscaleSharpness = window.UpscaleSharpness,
                    OnStarted = crash is null ? null : crash.BeginAsync,
                    Host = host,
                }, cts.Token).ConfigureAwait(false);
                if (result.Ok)
                {
                    if (crash is not null) await crash.DiscardAsync().ConfigureAwait(false);
                    return 0;
                }
                code = result.FailureCode!;
            }
            catch (OperationCanceledException)
            {
                if (crash is not null) await crash.DiscardAsync().ConfigureAwait(false);
                return 0;
            }
            catch (Exception e)
            {
                thrown = e;
            }
            return DesktopDriver.ReportFailure(args, code, crash is null ? null : await crash.KeepAsync(code, thrown).ConfigureAwait(false));
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }
}
