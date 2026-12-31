using System.Text.Json.Nodes;
using Icicle.Core;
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

/// <summary>The Steps that the Play App can show again: the first and the last one, and the one shown, which is the last one in the present.</summary>
/// <param name="Missing">The first change that playing again would miss, so that the game can continue only from the Steps up to it.</param>
/// <param name="Continuing">How many Steps have been played again on the way to the one shown, null while nothing is on its way there.</param>
public readonly record struct PlayPast(long First, long Last, long Shown, PlayMissed? Missing = null, long? Continuing = null);

/// <summary>A change that playing again would miss, as <c>play.history</c> names it.</summary>
public sealed record PlayMissed(long Step, string Kind, string What, string? Of);

/// <summary>The network that the Editor makes out between several players.</summary>
/// <param name="Delay">Milliseconds of the way in one direction.</param>
/// <param name="Jitter">Up to how many milliseconds longer it takes.</param>
/// <param name="Loss">How many of a hundred packets are lost and sent again.</param>
public readonly record struct PlayNetwork(double Delay, double Jitter, double Loss);

/// <summary>How far the App of a player is ahead of what is certain, in ticks, and how often in the last second it went back because another player did something else than it had guessed.</summary>
public readonly record struct PlayAhead(int Ticks, int Corrections);

/// <param name="Game">The App of player 1, which all tools of the Editor look at.</param>
/// <param name="Others">Those of the players after it, whose pictures the Game View shows as well.</param>
public sealed record PlaySessionOptions(
    AppSession Main,
    AppSession Game,
    IReadOnlyList<AppSession> Others,
    Func<string, string, JsonNode?, PreferenceFile, Task<bool>> Save,
    Action Changed,
    Func<Task> Leaving,
    Action<EditorToast>? Toast = null,
    Func<UiSurface?>? Surface = null);

/// <summary>
/// Manages the Play session (<see cref="PlayApp"/>, and an App for each further player): spawns via <c>host.create_app</c>, pauses/resumes/steps,
/// polls simulated time at 100 ms, and tears down via <c>host.dispose_app</c>, also when a clock poll fails.
/// It routes the Editor to an App: <see cref="Shown"/> and <see cref="AppOf"/> change only when <see cref="Frame"/>
/// tells the <see cref="OnEntered"/> and <see cref="OnLeft"/> listeners, on the frame thread and in order.
/// </summary>
public sealed class PlaySession
{
    public const string PlayApp = "play";
    /// <summary>The Plugin of a game for several; without it there is one player.</summary>
    internal const string NetPlugin = "icicle.net";
    private const double ClockMs = 100.0;
    // Slow enough to be read.
    private const double AheadMs = 1000.0;

    private readonly PlaySessionOptions _options;
    private readonly List<Action> _entered = [];
    private readonly List<Action> _left = [];
    private readonly List<Action> _moved = [];
    // Play starts and stops in a command, on the frame thread like Frame; listeners hear of them at the next Frame. True is entered, false is left.
    private readonly Queue<bool> _transitions = new();
    private bool _playing;
    private bool _focusGameView = true;
    private int _players = 1;
    private PlayNetwork _network;
    private IReadOnlyList<AppSession> _games = [];
    private PlayState _state = PlayState.Stopped;
    private PlayClock _clock;
    private bool _busy;
    private bool _creating;
    private readonly AppPoll _clockPoll;
    private readonly AppPoll _aheadPoll;
    private IReadOnlyList<(PlayAhead Shown, long Tick, long Corrections)> _ahead = [];
    private PlayPast? _past;
    private long? _target;
    private bool _showing;

    public PlayState State => _state;
    public bool FocusGameView => _focusGameView;
    public PlayClock Clock => _clock;

    /// <summary>Whether the open Project is a game for several.</summary>
    public bool ForSeveral { get; private set; }

    /// <summary>How many play when Play starts next.</summary>
    public int Players => ForSeveral ? _players : 1;

    public PlayNetwork Network => _network;

    /// <summary>The Apps of the players who play now, the first that of player 1; empty while nobody does.</summary>
    public IReadOnlyList<AppSession> Games => _playing ? _games : [];

    /// <summary>How far each of several players is ahead, in the order of <see cref="Games"/>; empty until it is known, and in a game whose players wait for each other.</summary>
    public IReadOnlyList<PlayAhead> Ahead => _playing && _ahead.Any(static one => one.Shown != default) ? [.. _ahead.Select(static one => one.Shown)] : [];

    /// <summary>The past Steps of a paused Play App, null while it runs. <see cref="PlayPast.Shown"/> is already the Step on its way.</summary>
    public PlayPast? Past => _target is { } target ? _past.GetValueOrDefault() with { Shown = target } : _past;

    /// <summary>Whether the Game View is in front, so that the row of past Steps is under its picture and not under that of the Viewport.</summary>
    public bool GameViewSeen { get; internal set; } = true;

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

    /// <summary>Runs <paramref name="listener"/> whenever the state, the clock or the past Steps of the Play App change, or how far ahead it is.</summary>
    public void OnMoved(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _moved.Add(listener);
    }

    private void Moved()
    {
        foreach (var listener in _moved) listener();
        _options.Changed();
    }

    public PlaySession(PlaySessionOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clockPoll = options.Game.Poll("play.poll_clock", ClockMs, ReadClockAsync, ApplyClock);
        _aheadPoll = options.Game.Poll("play.poll_ahead", AheadMs, () => Task.WhenAll(_games.Select(static game => game.CallAsync("net.state", new JsonObject()))), ApplyAhead);
    }

    /// <summary>Finds out whether the open Project is a game for several; to be called for each build of it.</summary>
    public async Task ReadProjectAsync()
    {
        JsonObject? read;
        try { read = await _options.Main.CallAsync("host.project", new JsonObject()) as JsonObject; }
        // No Project is open.
        catch (IcicleError) { read = null; }
        var several = read?["manifest"]?["plugins"]?[NetPlugin] is not null;
        if (several == ForSeveral) return;
        ForSeveral = several;
        _options.Changed();
    }

    public void Configure(JsonObject settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var table = settings["play"] as JsonObject;
        _focusGameView = !JsonNodeHelpers.TryGetBool(table?["focusGameView"], out var focus) || focus;
        double Number(string key, double least, double most) => JsonNodeHelpers.TryGetDouble(table?[key], out var number) ? Math.Clamp(number, least, most) : least;
        _players = (int)Number("players", 1, _options.Others.Count + 1);
        _network = new(Number("delay", 0, 1000), Number("jitter", 0, 1000), Number("loss", 0, 50));
    }

    /// <summary>Sets one number of the <see cref="Network"/>, by its name in the settings. It counts when Play starts next.</summary>
    public void SetNetwork(string key, double value)
    {
        _network = key switch
        {
            "delay" => _network with { Delay = value },
            "jitter" => _network with { Jitter = value },
            _ => _network with { Loss = value },
        };
        EditorAsync.Track(_options.Save("play", key, JsonValue.Create(value), PreferenceFile.Settings), "play.save_network");
        _options.Changed();
    }

    private Task CallGamesAsync(string method) => Task.WhenAll(_games.Select(game => game.CallAsync(method, new JsonObject())));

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
        if (_state == PlayState.Running && !_busy && _games.Count > 1) _aheadPoll.Tick(now);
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
                    AppSession[] others = [.. _options.Others.Take(Players - 1)];
                    var create = new JsonObject
                    {
                        ["appId"] = _options.Game.Id,
                        ["mode"] = "play",
                        ["sceneFrom"] = _options.Main.Id,
                        // One of several cannot go back on its own.
                        ["history"] = others.Length == 0,
                    };
                    if (others.Length > 0)
                    {
                        create["together"] = new JsonObject
                        {
                            ["appIds"] = JsonUtil.StringArray(others.Select(static app => app.Id)),
                            ["delay"] = _network.Delay, ["jitter"] = _network.Jitter, ["loss"] = _network.Loss,
                        };
                    }
                    await _options.Main.CallAsync("host.create_app", create);
                    _games = [_options.Game, .. others];
                }
                finally
                {
                    _busy = false;
                    _creating = false;
                }
                // A clock read from an earlier Play must neither set this Play's clock nor stop it.
                _clockPoll.Forget();
                _aheadPoll.Forget();
                (_clock, _ahead) = (default, []);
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
                await CallGamesAsync(pausing ? "app.pause" : "app.resume");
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
                    await CallGamesAsync("app.pause");
                    SetState(PlayState.Paused);
                }
                foreach (var other in _games.Skip(1)) await other.CallAsync("app.step", new JsonObject());
                var stepped = await _options.Game.CallAsync("app.step", new JsonObject()) as JsonObject;
                SetClock(stepped);
                // The Step made is one more to show, and the oldest one may have gone.
                _past = null;
                _clockPoll.Forget();
                Moved();
                return null;
            })
        {
            Icon = IconName.Step,
            Enabled = WhilePlaying,
        });

        void ShowCommand(string id, Func<MessageCatalog, string> title, IconName icon, Func<PlayPast, bool> can, Func<MessageCatalog, string> cannot, Func<PlayPast, long> step) =>
            registry.Register(new EditorCommand(
                Id: id,
                Title: title,
                Run: async (_, _) =>
                {
                    await ShowStepAsync(step);
                    return null;
                })
            {
                Description = static m => m.Get(I18nKeys.CommandsPlayPastHint),
                Icon = icon,
                Enabled = ctx => WhilePlaying(ctx) ?? (_games.Count > 1 ? static m => m.Get(I18nKeys.CommandsPlayPastForOne) : Past is { } past && !can(past) ? cannot : null),
            });

        ShowCommand("play.step-back", static m => m.Get(I18nKeys.CommandsPlayStepBack), IconName.ChevronLeft,
            static past => past.Shown > past.First, static m => m.Get(I18nKeys.CommandsPlayNoEarlierStep), static past => past.Shown - 1);
        ShowCommand("play.step-forward", static m => m.Get(I18nKeys.CommandsPlayStepForward), IconName.ChevronRight,
            static past => past.Shown < past.Last, static m => m.Get(I18nKeys.CommandsPlayIsNow), static past => past.Shown + 1);
        ShowCommand("play.now", static m => m.Get(I18nKeys.CommandsPlayNow), IconName.SkipForward,
            static past => past.Shown < past.Last, static m => m.Get(I18nKeys.CommandsPlayIsNow), static past => past.Last);

        registry.Register(new EditorCommand(
            Id: "play.continue",
            Title: static m => m.Get(I18nKeys.CommandsPlayContinue),
            Run: async (_, _) =>
            {
                await ContinueAsync();
                return null;
            })
        {
            Description = static m => m.Get(I18nKeys.CommandsPlayContinueHint),
            Icon = IconName.Play,
            Enabled = ctx => WhilePlaying(ctx) ?? (_games.Count > 1 ? static m => m.Get(I18nKeys.CommandsPlayPastForOne) : CannotContinue()),
        });

        registry.Register(new EditorCommand(
            Id: "play.players",
            Title: static m => m.Get(I18nKeys.CommandsPlayPlayers),
            Run: (_, args) =>
            {
                if (JsonNodeHelpers.TryGetInt64(args?["players"], out var players)) _players = (int)players;
                EditorAsync.Track(_options.Save("play", "players", JsonValue.Create(_players), PreferenceFile.Settings), "play.save_players");
                _options.Changed();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Avatar,
            Description = static m => m.Get(I18nKeys.CommandsPlayPlayersHint),
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["players"] = JsonSchemaValidator.IntegerSchema(1, _options.Others.Count + 1) }, required: ["players"]),
            Enabled = _ => !ForSeveral ? static m => m.Get(I18nKeys.CommandsPlayForOne) : _state != PlayState.Stopped ? static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying) : null,
            Ask = async ctx =>
            {
                var items = Enumerable.Range(1, _options.Others.Count + 1).Select(static players => new QuickPickItem<JsonNode>(
                    $"{players}", new JsonObject { ["players"] = players },
                    m => players == 1 ? m.Get(I18nKeys.CommandsPlayOnePlayer) : m.Format(I18nKeys.CommandsPlaySeveralPlayers, ("count", m.Formatters.Integer(players))))).ToArray();
                return await ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(static m => m.Get(I18nKeys.CommandsPlayPlayers), items, ActiveId: $"{_players}"));
            },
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

    /// <summary>
    /// Shows the Step that <paramref name="choose"/> picks from those kept, and pauses a Play App that runs. While an
    /// answer is under way only the newest pick waits, so a drag shows as many Steps as the App can keep up with.
    /// </summary>
    public async Task ShowStepAsync(Func<PlayPast, long> choose)
    {
        ArgumentNullException.ThrowIfNull(choose);
        if (_state == PlayState.Running)
        {
            await _options.Game.CallAsync("app.pause", new JsonObject());
            SetState(PlayState.Paused);
        }
        if (_past is null && await ReadPastAsync() is { } read) _past = read;
        if (Past is not { } past) return;
        _target = Math.Clamp(choose(past), past.First, past.Last);
        Moved();
        if (_showing) return;
        _showing = true;
        try
        {
            for (long? shown = null; _target is { } target && target != shown; shown = target)
            {
                SetClock(await _options.Game.CallAsync("play.show_step", new JsonObject { ["step"] = target == past.Last ? null : target }) as JsonObject);
                _past = past with { Shown = target, Continuing = null };
                Moved();
            }
        }
        finally
        {
            _showing = false;
            _target = null;
            // An answer read before says where it was then.
            _clockPoll.Forget();
            Moved();
        }
    }

    /// <summary>
    /// Has the game go on from the past Step shown: another Play App plays it all again up to there and takes the place of this
    /// one. <see cref="PlayPast.Continuing"/> tells how far it is, and showing any Step cancels it.
    /// </summary>
    public async Task ContinueAsync()
    {
        _past = _past.GetValueOrDefault() with { Continuing = 0 };
        _clockPoll.Forget();
        Moved();
        try
        {
            await _options.Main.CallAsync("host.continue_app", new JsonObject { ["appId"] = _options.Game.Id });
            _past = null;
        }
        catch (Exception ex)
        {
            if (_past is { } past) _past = past with { Continuing = null };
            // Cancelled.
            if (ex is IcicleError { Code: IcicleErrorCodes.Conflict }) return;
            throw;
        }
        finally
        {
            _clockPoll.Forget();
            Moved();
        }
    }

    private Func<MessageCatalog, string>? CannotContinue()
    {
        if (Past is not { } past || past.Shown == past.Last) return static m => m.Get(I18nKeys.CommandsPlayIsNow);
        if (past.Continuing is not null) return static m => m.Get(I18nKeys.CommandsPlayContinueBusy);
        if (past.Missing is not { } missing || past.Shown <= missing.Step) return null;
        return m => m.Format(
            missing.Kind switch
            {
                "edit" => I18nKeys.CommandsPlayMissedEdit,
                "console" => I18nKeys.CommandsPlayMissedConsole,
                "reload" => I18nKeys.CommandsPlayMissedReload,
                "save" => I18nKeys.CommandsPlayMissedSave,
                _ => I18nKeys.CommandsPlayMissedCall,
            },
            ("what", missing.What), ("of", missing.Of ?? ""), ("step", m.Formatters.Integer(missing.Step)));
    }

    private async Task<PlayPast?> ReadPastAsync()
    {
        if (await _options.Game.CallAsync("play.history", new JsonObject()) is not JsonObject read ||
            !JsonNodeHelpers.TryGetInt64(read["first"], out var first) ||
            !JsonNodeHelpers.TryGetInt64(read["last"], out var last) ||
            last == 0)
        {
            return null;
        }
        return new PlayPast(
            first,
            last,
            JsonNodeHelpers.TryGetInt64(read["shown"], out var shown) ? shown : last,
            read["missing"] is JsonObject missing && JsonNodeHelpers.TryGetInt64(missing["step"], out var step)
                ? new(step, missing["kind"]!.GetValue<string>(), missing["what"]!.GetValue<string>(), missing["of"]?.GetValue<string>())
                : null,
            JsonNodeHelpers.TryGetInt64(read["continuing"], out var continuing) ? continuing : null);
    }

    private void SetClock(JsonObject? read)
    {
        if (read is null) return;
        var time = JsonNodeHelpers.TryGetDouble(read["time"], out var tm) ? tm : _clock.Time;
        var frame = JsonNodeHelpers.TryGetInt64(read["frame"], out var fr) ? fr : _clock.Frame;
        _clock = new PlayClock(time, frame);
    }

    private async Task StopAsync()
    {
        _busy = true;
        EditorAsync.Track(_options.Leaving(), "play.leaving");
        try
        {
            await Task.WhenAll(_games.Select(game => _options.Main.CallAsync("host.dispose_app", new JsonObject { ["appId"] = game.Id })));
        }
        finally
        {
            _busy = false;
            SetState(PlayState.Stopped);
        }
    }

    private sealed record ClockRead(PlayState Asked, JsonObject? Info, PlayPast? Past, Exception? Error);

    // Any failure, transient ones included, ends this Play, so the read hands it to ApplyClock instead of throwing.
    private async Task<ClockRead> ReadClockAsync()
    {
        var asked = _state;
        try
        {
            var infos = await Task.WhenAll(_games.Select(static game => game.CallAsync("app.info", new JsonObject())));
            var info = infos[0] as JsonObject;
            // When a Step of one failed, the others would play on without it.
            if (info is not null && infos.Any(static one => JsonNodeHelpers.TryGetBool(one?["paused"], out var paused) && paused)) info["paused"] = true;
            return new ClockRead(asked, info, asked == PlayState.Paused && _games.Count == 1 ? await ReadPastAsync() : null, null);
        }
        catch (Exception ex)
        {
            return new ClockRead(asked, null, null, ex);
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
        if (_state != read.Asked || _busy || _showing || read.Info is not { } info) return;
        var paused = JsonNodeHelpers.TryGetBool(info["paused"], out var p) && p;
        if (paused && _state == PlayState.Running && _games.Count > 1) EditorAsync.Track(PauseAllAsync(), "play.pause_all");
        SetState(paused ? PlayState.Paused : PlayState.Running);
        var was = (_clock, _past);
        SetClock(info);
        if (paused) _past = read.Past ?? _past;
        if ((_clock, _past) != was) Moved();
    }

    private void ApplyAhead(JsonNode?[] states)
    {
        long Number(JsonNode? state, string key) => JsonNodeHelpers.TryGetInt64(state?[key], out var number) ? number : 0;
        var was = _ahead;
        _ahead = [.. states.Select((state, i) =>
        {
            var (tick, corrections) = (Number(state, "tick"), Number(state, "corrections"));
            var (from, before) = i < was.Count ? (was[i].Tick, was[i].Corrections) : (0, 0);
            return (new PlayAhead((int)Number(state, "ahead"), (int)Math.Round((corrections - before) * 60.0 / Math.Max(1, tick - from))), tick, corrections);
        })];
        if (!_ahead.Select(static one => one.Shown).SequenceEqual(was.Select(static one => one.Shown))) Moved();
    }

    /// <summary>Pauses the others too, and says why the one has stopped.</summary>
    private async Task PauseAllAsync()
    {
        await CallGamesAsync("app.pause");
        var apps = await _options.Main.CallAsync("host.apps") as JsonArray ?? [];
        var said = _games.Select(game => apps.FirstOrDefault(app => game.Id == app?["appId"]?.GetValue<string>())?["lastError"]?.GetValue<string>()).ToArray();
        var first = Array.FindIndex(said, static error => error is not null);
        if (first < 0) return;
        // A difference is said to all of them. The Console has only what player 1 says, so a fault of another needs its name.
        var isOfAll = Array.TrueForAll(said, error => error == said[first]);
        _options.Toast?.Invoke(new EditorToast(ToastKind.Error, static m => m.Get(I18nKeys.CommandsPlayStoppedForAll), Key: "play.stopped",
            LocalizedDetail: m => isOfAll ? said[first]! : $"{m.Format(I18nKeys.ViewportGamePlayer, ("number", m.Formatters.Integer(first + 1)))}: {said[first]}"));
    }

    private void SetState(PlayState next)
    {
        if (next == _state) return;
        var prev = _state;
        _state = next;
        _past = null;
        if (prev == PlayState.Stopped || next == PlayState.Stopped)
        {
            _transitions.Enqueue(next != PlayState.Stopped);
        }
        Moved();
    }
}
