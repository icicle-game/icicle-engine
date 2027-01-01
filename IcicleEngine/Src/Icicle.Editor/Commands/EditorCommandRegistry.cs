using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core.Protocol;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI.Icons;

namespace Icicle.Editor.Commands;

/// <summary>Origin of an Editor command invocation.</summary>
public enum CommandSource
{
    Key,
    Menu,
    ContextMenu,
    Palette,
    Button,
    Drop,
    Protocol,
}

public static class CommandSourceExtensions
{
    public static string ToProtocolName(this CommandSource source) => source switch
    {
        CommandSource.Key => "key",
        CommandSource.Menu => "menu",
        CommandSource.ContextMenu => "context-menu",
        CommandSource.Palette => "palette",
        CommandSource.Button => "button",
        CommandSource.Drop => "drop",
        CommandSource.Protocol => "protocol",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null),
    };
}

/// <summary>Stable error codes returned in <see cref="CommandOutcome"/>.</summary>
public static class CommandErrorCodes
{
    public const string UnknownCommand = "editor.unknown_command";
    public const string CommandDisabled = "editor.command_disabled";
    public const string InvalidArgs = "editor.invalid_args";
    public const string CommandFailed = "editor.command_failed";
}

public enum ToastKind
{
    Info,
    Warning,
    Error,
}

public sealed record EditorToast(
    ToastKind Kind,
    Func<MessageCatalog, string> Text,
    string? Detail = null,
    Func<MessageCatalog, string>? LocalizedDetail = null,
    IReadOnlyList<string>? Actions = null,
    string? Key = null)
{
    /// <summary>Says that <paramref name="title"/> failed, and why.</summary>
    public static EditorToast Failed(Func<MessageCatalog, string> title, string reason) =>
        new(ToastKind.Error, m => m.Format(I18nKeys.CommandsFailed, ("title", title(m))), Detail: reason);
}

/// <summary>Failure carrying its own user-facing <see cref="EditorToast"/> instead of the generic failure toast.</summary>
public sealed class CommandException(string message, EditorToast toast, Exception? innerException = null)
    : Exception(message, innerException)
{
    public EditorToast Toast { get; } = toast ?? throw new ArgumentNullException(nameof(toast));
}

/// <summary>One choice of a Quick Pick.</summary>
/// <param name="Name">Its accessible name, such as with a type only its icon shows; its label by default.</param>
/// <param name="Matches">Whether a search its label does not match finds it, such as by an Asset Id; by default its <paramref name="Id"/> may match.</param>
public sealed record QuickPickItem<T>(
    string Id,
    T Value,
    Func<MessageCatalog, string> Label,
    IconName? Icon = null,
    Func<MessageCatalog, string?>? Keys = null,
    Func<MessageCatalog, string>? DisabledReason = null,
    Func<MessageCatalog, string>? Tooltip = null,
    Func<MessageCatalog, string>? Group = null,
    bool Separator = false,
    Func<MessageCatalog, string>? Name = null,
    Func<string, bool>? Matches = null)
{
    /// <summary>The same choice with <paramref name="value"/> behind it.</summary>
    public QuickPickItem<TOther> With<TOther>(TOther value) =>
        new(Id, value, Label, Icon, Keys, DisabledReason, Tooltip, Group, Separator, Name, Matches);
}

/// <summary>What a command asks the user to choose from, in the Palette's overlay.</summary>
/// <param name="Resolve">Answers the item the typed text names, when none listed matches it.</param>
public sealed record QuickPickSpec<T>(
    Func<MessageCatalog, string> Placeholder,
    IReadOnlyList<QuickPickItem<T>> Items,
    string? ActiveId = null,
    string? Anchor = null,
    Action<T>? OnActive = null,
    Action? OnCancel = null,
    Func<string, Task<QuickPickItem<T>?>>? Resolve = null);

public sealed record InputBoxSpec(
    Func<MessageCatalog, string> Placeholder,
    string? Value = null,
    Func<string, Func<MessageCatalog, string>?>? Validate = null);

/// <summary>Host services available to every Editor command.</summary>
public interface IEditorServices
{
    ISelectionStore Selection { get; }
    string World { get; }
    Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null);
    Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec);
    Task<string?> InputBoxAsync(InputBoxSpec spec);
    void Status(Func<MessageCatalog, string> receipt);
    void Toast(EditorToast toast);
}

/// <summary>Per-run execution context passed to Editor commands.</summary>
public sealed class CommandContext
{
    private readonly Func<string, string, JsonObject?, Task<JsonNode?>> _call;
    private readonly Func<InputBoxSpec, Task<string?>> _inputBox;
    private readonly IEditorServices _services;
    private readonly string? _anchor;
    private readonly Action<string>? _onPromptOpened;

    public ISelectionStore Selection => _services.Selection;
    public string World => _services.World;
    public IUndoRecorder Group { get; }
    public CommandSource Source { get; }
    public bool Interactive { get; }

    internal CommandContext(
        IEditorServices services,
        IUndoRecorder group,
        CommandSource source,
        bool interactive,
        string? anchor = null,
        Func<string, string, JsonObject?, Task<JsonNode?>>? callOverride = null,
        Action<string>? onPromptOpened = null)
    {
        _services = services;
        Group = group;
        Source = source;
        Interactive = interactive;
        _anchor = anchor;
        _call = callOverride ?? services.CallAsync;
        _onPromptOpened = onPromptOpened;
        _inputBox = services.InputBoxAsync;
    }

    public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
        _call(appId, method, parameters);

    public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec)
    {
        _onPromptOpened?.Invoke("quick-pick");
        var anchored = _anchor is not null && spec.Anchor is null ? spec with { Anchor = _anchor } : spec;
        return _services.QuickPickAsync(anchored);
    }

    /// <summary>Tells who ran the command that a window of its own asks the user now.</summary>
    internal void Prompted() => _onPromptOpened?.Invoke("window");

    public Task<string?> InputBoxAsync(InputBoxSpec spec)
    {
        _onPromptOpened?.Invoke("input");
        return _inputBox(spec);
    }

    public void Status(Func<MessageCatalog, string> receipt) => _services.Status(receipt);
    public void Toast(EditorToast toast) => _services.Toast(toast);
}

/// <summary>Declarative definition of a named Editor command.</summary>
public sealed record EditorCommand(
    string Id,
    Func<MessageCatalog, string> Title,
    Func<CommandContext, JsonNode?, Task<JsonNode?>> Run)
{
    public Func<MessageCatalog, string?>? Description { get; init; }
    public IconName? Icon { get; init; }
    public ImmutableArray<string> Keys { get; init; }
    public bool HasExplicitKeys { get; init; }
    public string? When { get; init; }
    public bool? Repeat { get; init; }
    public bool Palette { get; init; } = true;
    public Func<CommandContext, string>? Burst { get; init; }
    public JsonObject? ParamsSchema { get; init; }
    public Func<JsonNode?, SchemaMismatch?>? CustomArgsValidator { get; init; }
    public Func<CommandContext, Task<(bool Provided, JsonNode? Args)>>? Ask { get; init; }
    public Func<CommandContext, Func<MessageCatalog, string>?>? Enabled { get; init; }
    public Func<CommandContext, bool>? Checked { get; init; }
}

/// <summary>Result of running an Editor command.</summary>
public sealed record CommandOutcome(
    bool Ok,
    JsonNode? Result = null,
    string? Code = null,
    string? Message = null)
{
    public static CommandOutcome Success(JsonNode? result = null) => new(true, result);
    public static CommandOutcome Failure(string code, string message) => new(false, null, code, message);
}

/// <summary>
/// Registry and executor for Editor commands, enforcing canonical command ids, the 28 declared
/// namespaces / 17 categories, immediate When Clause parsing, canonical shortcut validation,
/// non-blocking interactive prompts, and automatic undo grouping.
/// </summary>
public sealed partial class EditorCommandRegistry
{
    private sealed class NoopUndoRecorder : IUndoRecorder
    {
        public static readonly NoopUndoRecorder Instance = new();
        public void Record(UndoWrite write) { }
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]*(\.[a-z0-9]+(-[a-z0-9]+)*){1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex CommandIdRegex();

    /// <summary>All 28 declared command namespaces mapped to their 17 categories (<c>help</c> is reserved).</summary>
    public static readonly FrozenDictionary<string, string> Namespaces =
        new Dictionary<string, string>(28, StringComparer.Ordinal)
        {
            ["palette"] = "help",
            ["menu"] = "help",
            ["help"] = "help",
            ["app"] = "file",
            ["project"] = "file",
            ["scene"] = "file",
            ["edit"] = "edit",
            ["selection"] = "edit",
            ["settings"] = "edit",
            ["keymap"] = "edit",
            ["entity"] = "entity",
            ["view"] = "view",
            ["dock"] = "window",
            ["panel"] = "window",
            ["layout"] = "window",
            ["window"] = "window",
            ["play"] = "play",
            ["tool"] = "viewport",
            ["viewport"] = "viewport",
            ["game"] = "game",
            ["hierarchy"] = "hierarchy",
            ["inspector"] = "inspector",
            ["assets"] = "assets",
            ["console"] = "console",
            ["timeline"] = "timeline",
            ["animgraph"] = "anim-graph",
            ["vfx"] = "vfx-graph",
            ["profiler"] = "profiler",
            ["lightmap"] = "lightmap",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>All 18 distinct Editor command categories.</summary>
    public static readonly ImmutableArray<string> Categories =
        [.. Namespaces.Values.Distinct(StringComparer.Ordinal)];

    private readonly Func<IEditorServices> _services;
    private readonly Func<UndoStack> _undo;
    private readonly Action? _beforeRun;
    private readonly Func<string, string>? _joinOf;
    private readonly Dictionary<string, EditorCommand> _byId = new(StringComparer.Ordinal);
    private readonly List<EditorCommand> _ordered = [];

    public EditorCommandRegistry(
        Func<IEditorServices> services,
        Func<UndoStack> undo,
        Action? beforeRun = null,
        Func<string, string>? joinOf = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _undo = undo ?? throw new ArgumentNullException(nameof(undo));
        _beforeRun = beforeRun;
        _joinOf = joinOf;
    }

    public static bool IsValidCommandId(string id) =>
        !string.IsNullOrEmpty(id) && CommandIdRegex().IsMatch(id);

    /// <summary>Returns the category for <paramref name="commandId"/> based on its namespace, or null if unknown.</summary>
    public static string? GetCategory(string commandId)
    {
        if (string.IsNullOrEmpty(commandId)) return null;
        var dot = commandId.IndexOf('.', StringComparison.Ordinal);
        var ns = dot < 0 ? commandId : commandId[..dot];
        return Namespaces.TryGetValue(ns, out var category) ? category : null;
    }

    /// <summary>
    /// Registers <paramref name="given"/>, merging default keymap bindings when omitted.
    /// Throws on invalid id, unknown namespace, duplicate id, unparseable When Clause, or non-canonical chord.
    /// </summary>
    public void Register(EditorCommand given)
    {
        ArgumentNullException.ThrowIfNull(given);
        var id = given.Id;
        if (!IsValidCommandId(id))
            throw new ArgumentException($"Editor Command id \"{id}\" must look like <namespace>.<verb>[-<object>], all lowercase.", nameof(given));

        var ns = id[..id.IndexOf('.', StringComparison.Ordinal)];
        if (!Namespaces.ContainsKey(ns))
            throw new ArgumentException($"Editor Command \"{id}\" is in the Namespace \"{ns}\", which has no category.", nameof(given));

        if (_byId.ContainsKey(id))
            throw new InvalidOperationException($"Editor Command \"{id}\" is already registered.");

        Keymap.DefaultBindings.TryGetValue(id, out var defaults);
        var effectiveKeys = given.HasExplicitKeys || !given.Keys.IsDefault
            ? (given.Keys.IsDefault ? [] : given.Keys)
            : (defaults?.Keys ?? []);
        var effectiveWhen = given.When ?? defaults?.When;
        var effectiveRepeat = given.Repeat ?? defaults?.Repeat;

        if (effectiveWhen is not null)
            _ = WhenClause.Parse(effectiveWhen);

        foreach (var chord in effectiveKeys)
        {
            if (!string.Equals(Keymap.ParseChord(chord), chord, StringComparison.Ordinal))
            {
                throw new FormatException(
                    $"Editor Command \"{id}\" has the Shortcut \"{chord}\", which is not written as [Ctrl+][Alt+][Shift+][Meta+]<Key>.");
            }
        }

        var givenDesc = given.Description;
        var resolved = given with
        {
            Description = m => givenDesc?.Invoke(m) ?? (m.TryGet("descriptions", id, out var text) ? text : null),
            Keys = effectiveKeys,
            When = effectiveWhen,
            Repeat = effectiveRepeat,
        };

        _byId[id] = resolved;
        _ordered.Add(resolved);
    }

    public EditorCommand? Get(string id) =>
        _byId.TryGetValue(id, out var cmd) ? cmd : null;

    /// <summary>Registered commands in registration order.</summary>
    public IReadOnlyList<EditorCommand> List() => _ordered;

    public CommandContext CreateContext(CommandSource source, bool interactive) =>
        new(_services(), NoopUndoRecorder.Instance, source, interactive);

    /// <summary>Runs multiple commands inside a single Undo Group of the currently shown World.</summary>
    public async Task GroupAsync(
        UndoLabel label,
        CommandSource source,
        Func<Func<string, JsonNode?, Task<CommandOutcome>>, Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var stack = _undo();
        await stack.GroupAsync(label, group => body((id, args) => RunInAsync(stack, group, id, args, source)));
    }

    /// <summary>Runs command <paramref name="id"/> inside <paramref name="group"/>, an open Undo Group of <paramref name="stack"/>.</summary>
    public Task<CommandOutcome> RunInAsync(UndoStack stack, IUndoRecorder group, string id, JsonNode? args, CommandSource source) =>
        RunInternalAsync((stack, group), id, args, source, interactive: false, anchor: null);

    /// <summary>
    /// Executes command <paramref name="id"/>. <c>When</c> clauses affect shortcut/palette visibility only
    /// and never block direct execution.
    /// </summary>
    public Task<CommandOutcome> RunAsync(
        string id,
        JsonNode? args = null,
        CommandSource source = CommandSource.Protocol,
        bool interactive = false,
        string? anchor = null) =>
        RunInternalAsync(into: null, id, args, source, interactive, anchor);

    private async Task<CommandOutcome> RunInternalAsync(
        (UndoStack Stack, IUndoRecorder Group)? into,
        string id,
        JsonNode? args,
        CommandSource source,
        bool interactive,
        string? anchor)
    {
        if (!_byId.TryGetValue(id, out var command))
        {
            return CommandOutcome.Failure(
                CommandErrorCodes.UnknownCommand,
                $"No Editor Command \"{id}\"; editor.commands lists them.");
        }

        if (command.When is null || !command.When.Contains(ContextKeyNames.TextInputFocus, StringComparison.Ordinal))
            _beforeRun?.Invoke();

        var services = _services();
        var stack = _undo();
        var ctx = new CommandContext(services, NoopUndoRecorder.Instance, source, interactive, anchor);

        var disabled = command.Enabled?.Invoke(ctx);
        if (disabled is not null)
            return CommandOutcome.Failure(CommandErrorCodes.CommandDisabled, disabled(MessageCatalog.EnUs));

        Task<JsonNode?> RunRecorded(JsonNode? givenArgs, IUndoRecorder group)
        {
            var recordingCtx = new CommandContext(
                services,
                group,
                source,
                interactive,
                anchor,
                callOverride: async (appId, method, parameters) =>
                {
                    var result = await services.CallAsync(appId, method, parameters);
                    if (string.Equals(appId, services.World, StringComparison.Ordinal) &&
                        result is JsonObject obj &&
                        obj["inverse"] is JsonArray inverse)
                    {
                        group.Record(UndoWrite.FromInverse(inverse));
                    }
                    return result;
                });
            return command.Run(recordingCtx, givenArgs);
        }

        Task<JsonNode?> RunGrouped(JsonNode? givenArgs)
        {
            if (into is { } active && ReferenceEquals(active.Stack, stack))
                return RunRecorded(givenArgs, active.Group);

            var join = command.Burst is not null ? _joinOf?.Invoke(command.Burst(ctx)) : null;
            return stack.GroupAsync(
                m =>
                {
                    var title = command.Title(m);
                    return title.EndsWith('…') ? title[..^1] : title;
                },
                group => RunRecorded(givenArgs, group),
                join);
        }

        if (interactive && args is null && command.Ask is not null)
            return await AskNonBlockingAsync(command, services, ctx, source, anchor, RunGrouped);

        if (command.ParamsSchema is not null || command.CustomArgsValidator is not null)
        {
            var candidate = args ?? new JsonObject();
            var mismatch = command.ParamsSchema is not null
                ? JsonSchemaValidator.Validate(candidate, command.ParamsSchema, "args")
                : null;
            mismatch ??= command.CustomArgsValidator?.Invoke(candidate);
            if (mismatch is not null)
                return CommandOutcome.Failure(CommandErrorCodes.InvalidArgs, $"{mismatch.Path} {mismatch.Message}");

            return await ExecuteAsync(command, ctx, () => RunGrouped(candidate));
        }

        return await ExecuteAsync(command, ctx, () => RunGrouped(args));
    }

    private static async Task<CommandOutcome> AskNonBlockingAsync(
        EditorCommand command,
        IEditorServices services,
        CommandContext ctx,
        CommandSource source,
        string? anchor,
        Func<JsonNode?, Task<JsonNode?>> runGrouped)
    {
        var promptTcs = new TaskCompletionSource<CommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var askingCtx = new CommandContext(
            services,
            ctx.Group,
            source,
            interactive: true,
            anchor: anchor,
            onPromptOpened: kind => promptTcs.TrySetResult(
                CommandOutcome.Success(new JsonObject { ["prompted"] = kind })));

        var answered = ExecuteAsync(command, ctx, async () =>
        {
            var (provided, promptedArgs) = await command.Ask!(askingCtx);
            return provided ? await runGrouped(promptedArgs) : null;
        });

        var winner = await Task.WhenAny(promptTcs.Task, answered);
        return await winner;
    }

    private static async Task<CommandOutcome> ExecuteAsync(
        EditorCommand command,
        CommandContext ctx,
        Func<Task<JsonNode?>> action)
    {
        try
        {
            var result = await action();
            return CommandOutcome.Success(result);
        }
        catch (Exception ex)
        {
            var toast = ex is CommandException ce
                ? ce.Toast
                : EditorToast.Failed(command.Title, ex.Message);
            ctx.Toast(toast);
            return CommandOutcome.Failure(CommandErrorCodes.CommandFailed, ex.Message);
        }
    }
}
