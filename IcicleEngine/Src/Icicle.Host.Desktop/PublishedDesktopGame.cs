using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Host.Desktop;

/// <summary>The entry of a published desktop Game, AOT or split: checks its flags, then runs its bundle in a native window.</summary>
public static class PublishedDesktopGame
{
    /// <summary>The flags of a published desktop Game: the launch flags and the window flags of <c>icicle desktop</c>.</summary>
    public static IReadOnlyList<FlagSpec> Flags { get; } = [.. PublishedGame.Flags, .. LaunchFlags.Window];

    /// <summary>
    /// Runs the Game whose bundle is this executable's folder. Returns 0 when it closes or prints its help; 2 for an unknown
    /// flag or a bad value, after writing the problem and the help to stderr; otherwise the code
    /// <see cref="DesktopDriver.ReportFailure"/> gives for a failed start or Step.
    /// </summary>
    /// <param name="game">Creates the Game linked into the executable; <see langword="null"/> loads it from the Content Packs.</param>
    /// <param name="extras">The engine Plugins the bundle links: Render and the features the Game uses.</param>
    /// <param name="baked"><see langword="false"/> for a bundle published without baking.</param>
    public static Task<int> RunAsync(string[] args, string title, Func<IPlugin>? game, IReadOnlyList<PluginRef> extras, bool baked = true) =>
        RunAsync(AppContext.BaseDirectory, args, title, game, extras, baked);

    internal static async Task<int> RunAsync(string bundleDir, string[] args, string title, Func<IPlugin>? game,
        IReadOnlyList<PluginRef> extras, bool baked)
    {
        if (CliFlagParser.HasHelpFlag(args))
        {
            Console.WriteLine($"{title}\n{CliFlagParser.FormatUsage(Flags)}");
            return 0;
        }

        WindowLaunch window;
        PublishedGameFlags flags;
        try
        {
            var bag = CliFlagParser.ParseArgs(args, Flags);
            if (bag.Positionals.Count > 0)
                throw CliFlagParser.UsageError($"Unexpected arguments: {string.Join(' ', bag.Positionals)}.");
            window = LaunchFlags.ParseWindow(bag);
            flags = PublishedGameFlags.Parse(bag);
        }
        catch (IcicleError e)
        {
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine(CliFlagParser.FormatUsage(Flags));
            return 2;
        }

        try
        {
            return await RunGameAsync(bundleDir, args, window.Title ?? title, game, extras, baked, window, flags).ConfigureAwait(false);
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
        IReadOnlyList<PluginRef> extras, bool baked, WindowLaunch window, PublishedGameFlags flags)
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
            using var published = await PublishedGame.OpenAsync(new PublishedGameOptions
            {
                BundleDir = bundleDir,
                Game = game?.Invoke(),
                ExtraPlugins = extras,
                Flags = flags,
                Baked = baked,
                SettingsDir = bundleDir,
                PlayerStorage = launch => DesktopAppHost.PlayerStorageFor(title, launch),
            }, cts.Token).ConfigureAwait(false);
            var result = await DesktopDriver.RunAsync(new RunDesktopAppOptions
            {
                StopOnFailure = true,
                MaxFrames = window.MaxFrames,
                UpscaleQuality = window.UpscaleQuality,
                UpscaleSharpness = window.UpscaleSharpness,
                Host = new DesktopAppHostOptions
                {
                    App = published.Launch,
                    FixedDt = window.FixedDt,
                    Upscaler = window.Upscaler ?? "auto",
                    WatchCode = false,
                    Window = new DesktopWindowOptions
                    {
                        Title = title,
                        Width = window.Width ?? 1280,
                        Height = window.Height ?? 720,
                        Headless = window.Headless,
                    },
                },
            }, cts.Token).ConfigureAwait(false);
            return result.Ok ? 0 : DesktopDriver.ReportFailure(args, result.FailureCode);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }
}
