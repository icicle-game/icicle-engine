using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Render;

/// <summary>
/// Has a Game stand still after its first Step until its picture is whole: until all that it shows is loaded, and every pipeline that
/// draws it is built. The Game does not notice how long that takes, and what the player does before is not for it.
/// </summary>
public sealed class FirstPicture
{
    private readonly TaskCompletionSource _whole = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly App _app;
    // How many pipelines there were before the picture; null when one of them was not built yet.
    private int? _pipelines;

    private FirstPicture(App app) => _app = app;

    /// <summary>To call before the first Step of <paramref name="app"/>. It is done when the Game goes on, which is at once for a Game that does not render.</summary>
    public static async Task WholeAsync(App app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var input = app.World.FindObjectResource<InputFrameStore>(HostInputPlugin.InputFrame);
        input?.Ignore();
        if (app.World.FindObjectResource<Renderer>(Renderer.Resource) is { } renderer)
        {
            var first = new FirstPicture(app);
            Renderer.StateOf(renderer).FirstPicture = first;
            app.AwaitsPicture = true;
            await first._whole.Task.ConfigureAwait(false);
        }
        input?.Listen();
        AppDriver.Resume(app);
        app.AwaitsPicture = false;
    }

    /// <summary>Has the Game stand still: after its first Step there is no whole picture yet.</summary>
    internal void Wait() => AppDriver.Pause(_app);

    /// <summary>Ends the Game: there will be no picture.</summary>
    internal void GiveUp(string why) => AppDriver.Fail(_app, why);

    internal void Begin(PipelineCache pipelines) => _pipelines = pipelines.HasPending ? null : pipelines.Entries().Count;

    /// <summary>Whether the picture that was just drawn is whole. Otherwise the Game stands still, and <paramref name="again"/> asks for the next one when more is there.</summary>
    internal bool End(PipelineCache pipelines, Action again)
    {
        var loaded = _app.Assets.SettledAsync();
        if (loaded.IsCompleted && !pipelines.HasPending && _pipelines == pipelines.Entries().Count)
        {
            _whole.SetResult();
            return true;
        }
        Wait();
        _ = Task.WhenAll(loaded, pipelines.ReadyAsync()).ContinueWith(_ => again(), TaskScheduler.Default);
        return false;
    }
}
