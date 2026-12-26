using System.Text.Json.Nodes;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor;

public enum PlayState
{
    Stopped,
    Running,
    Paused,
}

public static class PlayStateExtensions
{
    public static string ToProtocolString(this PlayState state) => state switch
    {
        PlayState.Running => "running",
        PlayState.Paused => "paused",
        _ => "stopped",
    };
}

public readonly record struct PlayClock(double Time, long Frame);

public sealed record PlaySessionOptions(
    AppSession Main,
    AppSession Game,
    Func<string, string, JsonNode?, PreferenceFile, Task<bool>> Save,
    Action Changed,
    Func<Task> Leaving,
    Action<EditorToast>? Toast = null,
    Func<UiSurface?>? Surface = null);

/// <summary>
/// Manages the Play session (<see cref="PlayApp"/>): spawns via <c>host.create_app</c>, pauses/resumes/steps,
/// polls simulated time at 100 ms, and tears down via <c>host.dispose_app</c>, also when a clock poll fails.
/// It routes the Editor to an App: <see cref="Shown"/> and <see cref="AppOf"/> change only when <see cref="Frame"/>
/// tells the <see cref="OnEntered"/> and <see cref="OnLeft"/> listeners, on the frame thread and in order.
/// </summary>
public sealed class PlaySession
{
    public const string PlayApp = "play";
    private const double ClockMs = 100.0;

    private readonly PlaySessionOptions _options;
    private readonly List<Action> _entered = [];
    private readonly List<Action> _left = [];
    // Play starts and stops in a command, on the frame thread like Frame; listeners hear of them at the next Frame. True is entered, false is left.
    private readonly Queue<bool> _transitions = new();
    private bool _playing;
    private bool _focusGameView = true;
    private PlayState _state = PlayState.Stopped;
    private PlayClock _clock;
    private bool _busy;
    private bool _creating;
    private readonly AppPoll _clockPoll;

    public PlayState State => _state;
    public bool FocusGameView => _focusGameView;
    public PlayClock Clock => _clock;

    public AppSession Main => _options.Main;
    public AppSession Game => _options.Game;

    /// <summary>Whether the Editor shows the Play App: from the <see cref="OnEntered"/> listeners until the <see cref="OnLeft"/> ones.</summary>
    public bool Playing => _playing;

    /// <summary>The Play state as the Editor shows it: Stopped unless <see cref="Playing"/>, so it flips with <see cref="Playing"/>, not with <see cref="State"/>.</summary>
    public PlayState ShownState => !_playing ? PlayState.Stopped : _state == PlayState.Paused ? PlayState.Paused : PlayState.Running;

    /// <summary>Whether no Play App exists: Play is stopped and <c>host.create_app</c> is not cloning one from <see cref="Main"/>.</summary>
    public bool Stopped => _state == PlayState.Stopped && !_creating;

    /// <summary>The App the Editor shows: the Edit App, or the Play App while <see cref="Playing"/>.</summary>
    public AppSession Shown => _playing ? _options.Game : _options.Main;

    /// <summary>The App a Selection id names: a numbered <c>#n</c> id names a Play App Entity while <see cref="Playing"/>, any other id an Edit App one.</summary>
    public AppSession AppOf(string selectionId) =>
        _playing && SelectionIds.TryParseEntityNumber(selectionId, out _) ? _options.Game : _options.Main;

    /// <summary>Runs <paramref name="listener"/> on the frame thread once <see cref="Shown"/> is the Play App.</summary>
    public void OnEntered(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _entered.Add(listener);
    }

    /// <summary>Runs <paramref name="listener"/> on the frame thread once <see cref="Shown"/> is the Edit App again.</summary>
    public void OnLeft(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _left.Add(listener);
    }

    public PlaySession(PlaySessionOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clockPoll = options.Game.Poll("play.poll_clock", ClockMs, ReadClockAsync, ApplyClock);
    }

    public void Configure(JsonObject settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings["play"] is JsonObject table &&
            JsonNodeHelpers.TryGetBool(table["focusGameView"], out var fgv))
        {
            _focusGameView = fgv;
        }
        else
        {
            _focusGameView = true;
        }
    }

    /// <summary>Once per frame on the frame thread: tells the listeners every Play start and stop since the last frame, then polls the clock.</summary>
    public void Frame(double now)
    {
        var told = false;
        while (_transitions.TryDequeue(out var entered))
        {
            // Text being typed for an Entity belongs to the App it was typed for.
            foreach (var panel in new[] { PanelIds.Inspector, PanelIds.Hierarchy }) _options.Surface?.Invoke()?.EndText(panel);
            _playing = entered;
            told = true;
            foreach (var listener in entered ? _entered : _left) listener();
        }
        if (told) _options.Changed();

        if (_state != PlayState.Stopped && !_busy) _clockPoll.Tick(now);
    }

    public void Register(EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        Func<MessageCatalog, string>? WhilePlaying(CommandContext _) =>
            _state == PlayState.Stopped ? static m => m.Get(I18nKeys.CommandsAvailableWhilePlaying) : null;

        registry.Register(new EditorCommand(
            Id: "play.toggle",
            Title: m => _state == PlayState.Stopped ? m.Get(I18nKeys.CommandsPlayToggle) : m.Get(I18nKeys.CommandsPlayStop),
            Run: async (_, _) =>
            {
                if (_busy) return null;
                if (_state != PlayState.Stopped)
                {
                    await StopAsync();
                    return null;
                }
                _busy = true;
                try
                {
                    // Not creating yet: Leaving may rebuild Main first, so the Play App clones current code.
                    await _options.Leaving();
                    _creating = true;
                    await _options.Main.CallAsync("host.create_app", new JsonObject
                    {
                        ["appId"] = _options.Game.Id,
                        ["mode"] = "play",
                        ["sceneFrom"] = _options.Main.Id,
                    });
                }
                finally
                {
                    _busy = false;
                    _creating = false;
                }
                // A clock read from an earlier Play must neither set this Play's clock nor stop it.
                _clockPoll.Forget();
                _clock = default;
                SetState(PlayState.Running);
                return null;
            })
        {
            Description = m => _state == PlayState.Stopped ? null : m.Get(I18nKeys.CommandsPlayStopDescription),
            Icon = IconName.Play,
        });

        registry.Register(new EditorCommand(
            Id: "play.pause",
            Title: static m => m.Get(I18nKeys.CommandsPlayPause),
            Run: async (_, _) =>
            {
                var pausing = _state == PlayState.Running;
                await _options.Game.CallAsync(pausing ? "app.pause" : "app.resume", new JsonObject());
                SetState(pausing ? PlayState.Paused : PlayState.Running);
                return null;
            })
        {
            Icon = IconName.Pause,
            Enabled = WhilePlaying,
            Checked = _ => _state == PlayState.Paused,
        });

        registry.Register(new EditorCommand(
            Id: "play.step",
            Title: static m => m.Get(I18nKeys.CommandsPlayStep),
            Run: async (_, _) =>
            {
                if (_state == PlayState.Running)
                {
                    await _options.Game.CallAsync("app.pause", new JsonObject());
                    SetState(PlayState.Paused);
                }
                var stepped = await _options.Game.CallAsync("app.step", new JsonObject()) as JsonObject;
                if (stepped is not null)
                {
                    var time = JsonNodeHelpers.TryGetDouble(stepped["time"], out var tm) ? tm : _clock.Time;
                    var frame = JsonNodeHelpers.TryGetInt64(stepped["frame"], out var fr) ? fr : _clock.Frame;
                    _clock = new PlayClock(time, frame);
                }
                _options.Changed();
                return null;
            })
        {
            Icon = IconName.Step,
            Enabled = WhilePlaying,
        });

        registry.Register(new EditorCommand(
            Id: "play.toggle-focus-game-view",
            Title: static m => m.Get(I18nKeys.CommandsPlayFocusGameView),
            Run: (ctx, args) =>
            {
                _ = ctx;
                _focusGameView = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["enabled"], out var en)
                    ? en
                    : !_focusGameView;
                EditorAsync.Track(
                    _options.Save("play", "focusGameView", JsonValue.Create(_focusGameView), PreferenceFile.Settings),
                    "play.save_focus");
                _options.Changed();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["enabled"] = JsonSchemaValidator.BoolSchema(),
            }),
            Checked = _ => _focusGameView,
        });
    }

    private async Task StopAsync()
    {
        _busy = true;
        EditorAsync.Track(_options.Leaving(), "play.leaving");
        try
        {
            await _options.Main.CallAsync("host.dispose_app", new JsonObject { ["appId"] = _options.Game.Id });
        }
        finally
        {
            _busy = false;
            SetState(PlayState.Stopped);
        }
    }

    private sealed record ClockRead(PlayState Asked, JsonObject? Info, Exception? Error);

    // Any failure, transient ones included, ends this Play, so the read hands it to ApplyClock instead of throwing.
    private async Task<ClockRead> ReadClockAsync()
    {
        var asked = _state;
        try
        {
            return new ClockRead(asked, await _options.Game.CallAsync("app.info", new JsonObject()) as JsonObject, null);
        }
        catch (Exception ex)
        {
            return new ClockRead(asked, null, ex);
        }
    }

    private void ApplyClock(ClockRead read)
    {
        if (read.Error is { } ex)
        {
            EditorAsync.ReportIfUnexpected("play.poll_clock", ex);
            if (_busy || _state == PlayState.Stopped) return;
            _options.Toast?.Invoke(new EditorToast(ToastKind.Error, static m => m.Get(I18nKeys.CommandsPlayLost), Detail: ex.Message));
            EditorAsync.Track(StopAsync(), "play.poll_clock");
            return;
        }
        if (_state != read.Asked || _busy || read.Info is not { } info) return;
        var paused = JsonNodeHelpers.TryGetBool(info["paused"], out var p) && p;
        SetState(paused ? PlayState.Paused : PlayState.Running);
        var time = JsonNodeHelpers.TryGetDouble(info["time"], out var tm) ? tm : _clock.Time;
        var frame = JsonNodeHelpers.TryGetInt64(info["frame"], out var fr) ? fr : _clock.Frame;
        var next = new PlayClock(time, frame);
        if (next != _clock)
        {
            _clock = next;
            _options.Changed();
        }
    }

    private void SetState(PlayState next)
    {
        if (next == _state) return;
        var prev = _state;
        _state = next;
        if (prev == PlayState.Stopped || next == PlayState.Stopped)
        {
            _transitions.Enqueue(next != PlayState.Stopped);
        }
        _options.Changed();
    }
}
