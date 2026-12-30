using System.Diagnostics;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;

namespace Icicle.Host.Desktop;

/// <summary>Plays the recording of a failed game again in the same published game.</summary>
internal static class PublishedReplay
{
    /// <summary>Reads a recording of <paramref name="game"/>; one of another build is refused, for it would come out different.</summary>
    public static async Task<RunScript> ReadAsync(string path, PublishedBuild game)
    {
        var script = await GameplayRecordingFile.ReadAsync(path).ConfigureAwait(false);
        if (script.Recording is not { Machine: not null } recording)
            throw GameplayRecordingFile.NotPublished(path);
        if ((recording.Build, recording.Content) != (game.Build, game.Content))
        {
            throw new IcicleError(IcicleErrorCodes.InvalidScript,
                $"The recording is of another build, {recording.Build} with the packs {recording.Content}. This one is {game.Build} with the packs {game.Content}.");
        }
        return script;
    }

    /// <summary>Returns 0 when the game came to the same end, else 1. A window shows it at its own speed; without one it runs as fast as it can.</summary>
    public static async Task<int> RunAsync(DesktopAppHostOptions options, RunScript script, CancellationToken ct)
    {
        var recording = script.Recording!;
        var replay = new RecordingReplay(recording, static line => Console.Error.WriteLine($"[replay] {line}"));
        RecordingPlayer? player = null;
        Exception? failure = null;
        try
        {
            await using var host = await DesktopAppHost.CreateAsync(options with { Paused = true, ProjectStorage = _ => replay.Storage }, ct).ConfigureAwait(false);
            player = new RecordingPlayer(host.AppHost.TryGetApp("main")!, script, (width, height, scale) =>
            {
                if (!host.Window.Resize(width, height, scale))
                    Console.Error.WriteLine($"[replay] The window is {host.Window.Target.Width}x{host.Window.Target.Height} and not {width}x{height} as in the recording: the pointer can hit something else.");
            });
            var played = Stopwatch.StartNew();
            var due = TimeSpan.Zero;
            while (player.Done < player.Count)
            {
                if (ct.IsCancellationRequested || host.Window.CloseRequested) return 0;
                await host.Thread.InvokeAsync(() =>
                {
                    host.Window.PollGpu();
                    // Keeps the window alive. What is pressed now is not part of it.
                    host.Window.Input.Drain();
                }).ConfigureAwait(false);
                due += TimeSpan.FromSeconds(recording.Deltas[player.Done]);
                try { await player.StepAsync(step => host.Thread.InvokeAsync(step), ct).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    failure = e;
                    break;
                }
                await host.Window.FlushAsync().ConfigureAwait(false);
                if (!options.Window.Headless && due > played.Elapsed) await Task.Delay(due - played.Elapsed, ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException && player is null)
        {
            failure = e;
        }
        return replay.End(failure is null || player is null ? player?.Done ?? 0 : player.Done + 1, player?.Differs, failure) ? 0 : 1;
    }
}
