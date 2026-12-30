using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.UI.Icons;

namespace Icicle.Editor;

/// <summary>Configuration for <see cref="GameCode"/>.</summary>
public sealed record GameCodeOptions(
    AppSession Main,
    Func<bool> Ready,
    Func<Func<MessageCatalog, string>?> Refused,
    Func<Task> CancelGestures,
    Action<Func<MessageCatalog, string>> Status,
    Action<EditorToast> Toast,
    Action<string> Dismiss);

/// <summary>
/// Tracks game script change counts reported by <c>host.apps</c>, hot-rebuilds <c>main</c> when idle,
/// tracks compilation errors, and registers <c>project.rebuild</c>.
/// </summary>
public sealed class GameCode
{
    public const string FailedToastKey = "rebuild";

    private readonly GameCodeOptions _options;
    private readonly AppPoll _poll;
    private string? _tried;
    // The latest rebuild: never faults, and ends with what made it fail, or null.
    private Task<Exception?> _building = Task.FromResult<Exception?>(null);

    public string? LastError { get; private set; }
    public bool IsBuilding => !_building.IsCompleted;

    public GameCode(GameCodeOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _poll = options.Main.Poll("game_code.poll", AppSession.StatsMs, FindMainAppAsync, Follow);
    }

    /// <summary>Once per Editor frame: polls <c>host.apps</c> and triggers hot-rebuild on unseen code changes.</summary>
    public void Frame(double now) => _poll.Tick(now);

    /// <summary>
    /// Resolves once <c>main</c> runs the latest code: waits for a rebuild in flight however long it takes, then rebuilds an
    /// unseen change. Throws a <see cref="CommandException"/> with the reason when the latest code does not build, or when
    /// a rebuild this call waited for failed; a rebuild that ended before the call told its own failure.
    /// </summary>
    public async Task CurrentAsync()
    {
        var failed = _building.IsCompleted ? null : await _building;
        var waited = _building;
        try { await FollowAsync(); }
        catch (Exception ex) { EditorAsync.ReportIfUnexpected("game_code.follow", ex); }
        if (_building != waited) failed = await _building;
        var reason = LastError ?? failed?.Message;
        if (reason is not null)
            throw new CommandException($"Main does not run the latest code: {reason}", BuildFailedToast(reason));
    }

    /// <summary>Why the Game cannot be built now, or null when it can.</summary>
    public Func<MessageCatalog, string>? Refused() => _options.Refused();

    /// <summary>Gives the Project these Optional Plugins, options by id, and rebuilds <c>main</c> with them. Returns those it had.</summary>
    /// <param name="stepping">Whether the undo stack does it: it waits for no gesture and no rebuild then, which wait for the stack.</param>
    public async Task<JsonObject> SetPluginsAsync(JsonObject plugins, bool stepping = false)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        if (!stepping) await _building;
        var made = MakeAsync();
        _building = FailureOfAsync(Task.WhenAll(_building, made));
        return await made;

        async Task<JsonObject> MakeAsync()
        {
            if (!stepping) await _options.CancelGestures();
            var answer = await _options.Main.CallAsync("host.set_plugins", new JsonObject { ["plugins"] = plugins.DeepClone() });
            LastError = null;
            _options.Dismiss(FailedToastKey);
            return (JsonObject)answer!["previous"]!;
        }
    }

    public void Register(EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new EditorCommand(
            Id: "project.rebuild",
            Title: static m => m.Get(I18nKeys.CommandsProjectRebuild),
            Run: async (_, _) =>
            {
                await _building;
                var app = await FindMainAppAsync();
                var made = RebuildAsync(app);
                _building = FailureOfAsync(made);
                await made;
                return null;
            })
        {
            Icon = IconName.Reset,
            Enabled = _ => Refused(),
        });
    }

    private async Task FollowAsync() => Follow(await FindMainAppAsync());

    private void Follow(JsonObject? app)
    {
        var change = ChangeTagOf(app);
        if (change is null || string.Equals(change, _tried, StringComparison.Ordinal) || !_options.Ready())
            return;
        _building = AutoRebuildAsync(app);
    }

    private async Task<Exception?> AutoRebuildAsync(JsonObject? app)
    {
        try
        {
            await RebuildAsync(app);
            return null;
        }
        catch (CommandException ce)
        {
            _options.Toast(ce.Toast);
            return ce;
        }
        catch (Exception ex)
        {
            // Not a build error: another client rebuilding first, or main gone.
            EditorAsync.ReportIfUnexpected("game_code.rebuild", ex);
            return ex;
        }
    }

    private static async Task<Exception?> FailureOfAsync(Task rebuild)
    {
        try
        {
            await rebuild;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private async Task RebuildAsync(JsonObject? app)
    {
        _tried = ChangeTagOf(app);
        await _options.CancelGestures();
        try
        {
            await _options.Main.CallAsync("host.rebuild_app", new JsonObject { ["appId"] = _options.Main.Id });
        }
        catch (Exception ex)
        {
            var latest = await FindMainAppAsync();
            var reason = latest is not null && JsonNodeHelpers.TryGetString(latest["lastError"], out var err) ? err : null;
            LastError = reason;
            if (reason is null) throw;
            throw new CommandException(ex.Message, BuildFailedToast(reason), ex);
        }

        LastError = null;
        _options.Dismiss(FailedToastKey);
        _options.Status(static m => m.Get(I18nKeys.CommandsRebuilt));
    }

    private async Task<JsonObject?> FindMainAppAsync()
    {
        var apps = await _options.Main.CallAsync("host.apps") as JsonArray;
        if (apps is null) return null;
        foreach (var item in apps)
        {
            if (item is JsonObject obj &&
                JsonNodeHelpers.TryGetString(obj["appId"], out var id) &&
                string.Equals(id, _options.Main.Id, StringComparison.Ordinal))
            {
                return obj;
            }
        }
        return null;
    }

    private static string? ChangeTagOf(JsonObject? app)
    {
        if (app is null) return null;
        if (!JsonNodeHelpers.TryGetInt64(app["codeChanges"], out var count) || count == 0)
            return null;
        var instance = JsonNodeHelpers.TryGetString(app["instance"], out var inst) ? inst : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{instance} {count}");
    }

    private static EditorToast BuildFailedToast(string detail) => new(
        ToastKind.Error,
        static m => m.Get(I18nKeys.CommandsRebuildFailed),
        Detail: detail,
        Actions: ["project.rebuild"],
        Key: FailedToastKey);

}
