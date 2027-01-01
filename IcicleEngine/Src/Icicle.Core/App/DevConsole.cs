using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

public readonly record struct ConsoleLine(string Text, bool IsError = false, bool IsInput = false);

/// <param name="Text">What goes into the line.</param>
/// <param name="Value">What a variable of that name holds now.</param>
/// <param name="Hint">What the name takes and is for, or what sets this value apart.</param>
public sealed record ConsoleSuggestion(string Text, string Value, string Hint);

/// <summary>What can stand in a line from <paramref name="Start"/> to <paramref name="End"/>, the likeliest first.</summary>
public sealed record ConsoleCompletion(int Start, int End, IReadOnlyList<ConsoleSuggestion> Items);

/// <summary>The command line of a running App: what it can do, what it has said, and the line being typed.</summary>
public sealed class DevConsole : IResource<DevConsole>
{
    static ResourceDefinition<DevConsole> IResource<DevConsole>.Definition => Resource;

    public const int MaxOutput = 500;

    public static ResourceDefinition<DevConsole> Resource { get; } =
        ResourceDefinition.DefineObject<DevConsole>("icicle.DevConsole", state: false);

    // Its own commands have no dot in their names, so no Plugin can add one of the same name.
    private static readonly (string Name, string Usage, string Description)[] BuiltIn =
    [
        ("help", "help [text]", "Lists the names that contain a text."),
        ("reset", "reset <name>", "Undoes what was set here, for one variable or for all."),
        ("clear", "clear", "Empties this list."),
    ];

    private const int MaxHistory = 100;
    private const int PageLines = 10;
    private const int WheelLines = 3;
    private static readonly HostImeState Typing = new((0f, 0f, 1f, 1f), Latin: true);

    private readonly World _world;
    private readonly IHostInput? _host;
    private readonly SortedDictionary<string, ConsoleVariable> _variables = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<string, ConsoleCommand> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ConsoleLine> _output = [];
    private readonly List<string> _history = [];

    // What was typed, which stays while the keys go through suggestions or earlier lines.
    private string _typed = "";
    private int _historyAt;
    private bool _composing;
    private bool _keyTypes;
    private Task<string>? _pasting;

    /// <summary>Told every line before it runs, wherever it was typed.</summary>
    internal Action<string>? Ran { get; set; }

    public DevConsole(World world, IRegistry registry, IHostInput? host = null)
    {
        _world = world;
        _host = host;
        foreach (var entry in registry.GetEntries(ConsoleVariable.Kind).Where(static e => e.Enabled)) _variables.Add(entry.Value.Id, entry.Value);
        foreach (var entry in registry.GetEntries(ConsoleCommand.Kind).Where(static e => e.Enabled)) _commands.Add(entry.Value.Id, entry.Value);
    }

    /// <summary>What was run and what it said, oldest first.</summary>
    public IReadOnlyList<ConsoleLine> Output => _output;

    /// <summary>The Window it is open in, or null while it is closed.</summary>
    public string? Window { get; private set; }

    public string Line { get; private set; } = "";
    public int Caret { get; private set; }

    /// <summary>What the word at the caret can be, as it was typed.</summary>
    public ConsoleCompletion Suggestions { get; private set; } = new(0, 0, []);

    /// <summary>Which of the <see cref="Suggestions"/> is in the line, or -1.</summary>
    public int Picked { get; private set; } = -1;

    /// <summary>Another number after everything that can change what it shows.</summary>
    public int Revision { get; private set; }

    /// <summary>How many lines of <see cref="Output"/> are below the last one shown.</summary>
    public int Scroll { get; private set; }

    /// <summary>
    /// Runs the commands of <paramref name="line"/>, parted by <c>;</c>, and returns what they said. A name alone tells its value, a name
    /// and a value set it. One that fails says why, and the ones after it still run.
    /// </summary>
    public IReadOnlyList<ConsoleLine> Run(string line)
    {
        Ran?.Invoke(line);
        Revision++;
        var said = new List<ConsoleLine>();
        var clear = false;
        foreach (var words in ConsoleText.Split(line))
        {
            if (words.Count == 0) continue;
            if (Is(words[0], "clear"))
            {
                clear = true;
                said.Clear();
                continue;
            }
            try
            {
                RunOne(CollectionsMarshal.AsSpan(words), text => said.Add(new ConsoleLine(text)));
            }
            catch (Exception ex)
            {
                // Whatever a command throws is for whoever typed it, not for the game.
                said.Add(new ConsoleLine(ex.Message, IsError: true));
            }
        }
        if (clear) _output.Clear();
        else _output.Add(new ConsoleLine($"> {line.Trim()}", IsInput: true));
        _output.AddRange(said);
        if (_output.Count > MaxOutput) _output.RemoveRange(0, _output.Count - MaxOutput);
        return said;
    }

    /// <summary>
    /// What the word at <paramref name="caret"/> can be: a name that begins with it, then one that contains it, or a value for the
    /// name in front of it.
    /// </summary>
    public ConsoleCompletion Complete(string line, int caret)
    {
        var words = ConsoleText.Split(line[..caret])[^1];
        var inWord = words.Count > 0 && words[^1].End == caret;
        var place = inWord ? words.Count - 1 : words.Count;
        var typed = inWord ? words[^1].Text : "";
        var start = inWord ? words[^1].Start : caret;
        var end = inWord ? ConsoleText.Split(line).SelectMany(static w => w).First(w => w.Start == start).End : caret;

        ConsoleSuggestion[] Named(IEnumerable<ConsoleSuggestion> names) =>
        [
            .. names.Where(s => s.Text.Contains(typed, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => !s.Text.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                .ThenBy(static s => s.Text, StringComparer.OrdinalIgnoreCase),
        ];
        var every = _variables.Values.Select(About).Concat(_commands.Values.Select(About));
        IEnumerable<ConsoleSuggestion> items;
        if (place == 0) items = inWord ? Named(every.Concat(BuiltIn.Select(static b => new ConsoleSuggestion(b.Name, "", b.Description)))) : [];
        else if (Is(words[0], "help")) items = place == 1 ? Named(every) : [];
        else if (Is(words[0], "reset"))
            items = place == 1 ? Named(_variables.Values.Where(v => v.IsSet(_world)).Select(About).Append(new ConsoleSuggestion("all", "", "Undoes everything that was set here."))) : [];
        else
        {
            items = ValuesFor(words[0].Text, place - 1).Where(s => s.Text.StartsWith(typed, StringComparison.OrdinalIgnoreCase));
            // All the numbers of a vector are offered at once, in place of those that are there.
            if (inWord && place == 1 && _variables.TryGetValue(words[0].Text, out var variable) && ConsoleText.Words(variable.Field) > 1)
                end = ConsoleText.Split(line).First(w => w.Count > 1 && w[1].Start == start)[^1].End;
        }
        return new ConsoleCompletion(start, end, [.. items]);
    }

    private ConsoleSuggestion About(ConsoleVariable v) => new(v.Id, Shown(v), What(v));

    // One that cannot be read now does not keep the others from being listed.
    private string Shown(ConsoleVariable v)
    {
        try { return ConsoleText.Format(v.Field, v.Read(_world)); }
        catch (Exception ex) { return $"({ex.Message})"; }
    }

    private static ConsoleSuggestion About(ConsoleCommand c) =>
        new(c.Id, "", string.Join(". ", new[] { Usage(c), c.Description }.Where(static text => text.Length > 0)));

    private static string What(ConsoleVariable v) => $"{ConsoleText.Describe(v.Field)}{(v.Description.Length > 0 ? $". {v.Description}" : "")}";

    private static string Usage(ConsoleCommand c) => string.Join(' ', c.Parameters.Select(static p => $"<{p.Name}>"));

    // The values worth offering for the word after `name` at `place`: every one there is, or the two that are known.
    private IEnumerable<ConsoleSuggestion> ValuesFor(string name, int place)
    {
        if (_commands.TryGetValue(name, out var command))
        {
            foreach (var (_, field) in command.Parameters)
            {
                if (place == 0) return ConsoleText.Choices(field).Select(static text => new ConsoleSuggestion(text, "", ""));
                place -= ConsoleText.Words(field);
            }
            return [];
        }
        if (place != 0 || !_variables.TryGetValue(name, out var variable)) return [];
        var now = Shown(variable);
        var usual = ConsoleText.Format(variable.Field, variable.Default);
        var choices = ConsoleText.Choices(variable.Field);
        return (choices.Count > 0 ? choices : [now, usual]).Distinct().Select(text => new ConsoleSuggestion(
            text, "", (text == now, text == usual) switch { (true, true) => "now, default", (true, false) => "now", (false, true) => "default", _ => "" }));
    }

    /// <summary>Opens it in <paramref name="window"/>, or closes it without one.</summary>
    public void Open(string? window)
    {
        Show(window);
        // Whatever key asked for this may still be on its way as a character.
        _keyTypes = true;
        Revision++;
    }

    /// <summary>Takes the input of this Step that is for it. While it is open, the game gets nothing of its Window but releases.</summary>
    internal void Step(InputFrameStore frame)
    {
        // The UI of the game, which knows nothing of the console, may have changed it since.
        if (Window is { } open) _host?.SetImeState(open, Typing);
        if (_pasting is { IsCompleted: true } pasted)
        {
            _pasting = null;
            Revision++;
            if (pasted.IsCompletedSuccessfully && Window is not null) Insert(pasted.Result);
        }
        for (var i = 0; i < frame.Events.Count; i++)
        {
            if (!Take(frame.Events[i])) continue;
            frame.Take(i);
            Revision++;
        }
    }

    private bool Take(HostInputEvent input)
    {
        const InputModifier Shortcut = InputModifier.Control | InputModifier.Alt | InputModifier.Meta;
        switch (input)
        {
            case KeyInputEvent { Code: "Backquote" } key when !_composing && (key.Modifiers & Shortcut) == 0:
                // The key types a character too, which is for nobody.
                _keyTypes = key.Phase == KeyPhase.Down;
                if (!_keyTypes) return false;
                if (!key.Repeat) Show(Window == key.Window ? null : key.Window);
                return true;
            case KeyInputEvent { Phase: KeyPhase.Down }:
                _keyTypes = false;
                break;
            case TextInputEvent or ImeInputEvent { Phase: ImePhase.Commit } when _keyTypes:
                return true;
        }
        if (Window is null || input.Window != Window) return false;
        switch (input)
        {
            case KeyInputEvent { Phase: KeyPhase.Down } key:
                if (!_composing) Press(key.Code, (key.Modifiers & (InputModifier.Control | InputModifier.Meta)) != 0);
                return true;
            case TextInputEvent text:
                Insert(text.Text);
                return true;
            case ImeInputEvent ime:
                _composing = ime.Phase is ImePhase.Start or ImePhase.Update;
                if (ime.Phase == ImePhase.Commit) Insert(ime.Text);
                return true;
            case WheelInputEvent wheel:
                ScrollBy(-Math.Sign(wheel.Dy) * WheelLines);
                return true;
            case PointerInputEvent { Phase: PointerPhase.Down or PointerPhase.Move }:
            case TouchInputEvent { Phase: TouchPhase.Start or TouchPhase.Move }:
            case GamepadInputEvent:
                return true;
            default:
                return false;
        }
    }

    private void Show(string? window)
    {
        if (Window is { } old) _host?.SetImeState(old, null);
        Window = window;
        _composing = false;
        if (window is not null) _host?.SetImeState(window, Typing);
    }

    private void Press(string code, bool control)
    {
        switch (code)
        {
            case "Escape": Show(null); break;
            case "Enter" or "NumpadEnter": Enter(); break;
            case "Tab" when Suggestions.Items.Count > 0: Take(Math.Max(0, Picked)); break;
            case "ArrowDown" when _historyAt < _history.Count: Recall(_historyAt + 1); break;
            case "ArrowDown" when Suggestions.Items.Count > 0: Pick(Math.Min(Picked + 1, Suggestions.Items.Count - 1)); break;
            case "ArrowUp" when Picked >= 0: Pick(Picked - 1); break;
            case "ArrowUp" when _historyAt > 0: Recall(_historyAt - 1); break;
            case "ArrowLeft": Caret = Before(Caret, control); break;
            case "ArrowRight": Caret = After(Caret, control); break;
            case "Home": Caret = 0; break;
            case "End": Caret = Line.Length; break;
            case "Backspace": Cut(Before(Caret, control), Caret); break;
            case "Delete": Cut(Caret, After(Caret, control)); break;
            case "PageUp": ScrollBy(PageLines); break;
            case "PageDown": ScrollBy(-PageLines); break;
            case "KeyV" when control && _host is not null:
                _pasting = _host.ReadClipboardAsync();
                // A stopped game takes no Step until something asks for one.
                _pasting.ContinueWith(_ => _world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request(), TaskScheduler.Default);
                break;
        }
    }

    private void Enter()
    {
        if (Line.Trim().Length == 0) return;
        if (_history.Count == 0 || _history[^1] != Line) _history.Add(Line);
        if (_history.Count > MaxHistory) _history.RemoveAt(0);
        var line = Line;
        Edit("", 0);
        Scroll = 0;
        Run(line);
    }

    // Every change that is not a way through the suggestions or the history: what is typed now.
    private void Edit(string line, int caret)
    {
        _typed = Line = line;
        Caret = caret;
        Picked = -1;
        _historyAt = _history.Count;
        Suggestions = Complete(line, caret);
    }

    private void Insert(string text)
    {
        var plain = string.Concat(text.Select(static c => c is '\n' or '\t' ? ' ' : c).Where(static c => !char.IsControl(c)));
        Edit(Line.Insert(Caret, plain), Caret + plain.Length);
    }

    private void Cut(int from, int to)
    {
        if (from < to) Edit(Line.Remove(from, to - from), from);
    }

    private string With(string text) => string.Concat(_typed.AsSpan(0, Suggestions.Start), text, _typed.AsSpan(Suggestions.End));

    private void Pick(int item)
    {
        Picked = item;
        var text = item < 0 ? null : Suggestions.Items[item].Text;
        Line = text is null ? _typed : With(text);
        Caret = text is null ? Suggestions.End : Suggestions.Start + text.Length;
    }

    private void Take(int item)
    {
        var text = Suggestions.Items[item].Text;
        // What a name takes comes next.
        if (_variables.ContainsKey(text) || text is "help" or "reset" || (_commands.TryGetValue(text, out var command) && command.Parameters.Count > 0)) text += " ";
        Edit(With(text), Suggestions.Start + text.Length);
    }

    private void Recall(int at)
    {
        _historyAt = at;
        Line = at < _history.Count ? _history[at] : _typed;
        Caret = Line.Length;
        Picked = -1;
        Suggestions = at < _history.Count ? new(0, 0, []) : Complete(Line, Caret);
    }

    private void ScrollBy(int lines) => Scroll = Math.Clamp(Scroll + lines, 0, Math.Max(0, _output.Count - 1));

    private int Before(int at, bool word)
    {
        if (at == 0) return 0;
        if (!word) return at - (at > 1 && char.IsLowSurrogate(Line[at - 1]) ? 2 : 1);
        while (at > 0 && Line[at - 1] == ' ') at--;
        while (at > 0 && Line[at - 1] != ' ') at--;
        return at;
    }

    private int After(int at, bool word)
    {
        if (at == Line.Length) return at;
        if (!word) return at + (at + 1 < Line.Length && char.IsHighSurrogate(Line[at]) ? 2 : 1);
        while (at < Line.Length && Line[at] != ' ') at++;
        while (at < Line.Length && Line[at] == ' ') at++;
        return at;
    }

    private static bool Is(ConsoleText.Token word, string name) => string.Equals(word.Text, name, StringComparison.OrdinalIgnoreCase);

    private void RunOne(Span<ConsoleText.Token> words, Action<string> print)
    {
        var name = words[0].Text;
        var rest = words[1..];
        if (Is(words[0], "help"))
        {
            Help(rest.Length == 0 ? null : rest[0].Text, print);
        }
        else if (Is(words[0], "reset"))
        {
            Reset(rest, print);
        }
        else if (_variables.TryGetValue(name, out var variable))
        {
            if (rest.Length == 0)
            {
                print(Holds(variable));
                print($"  {ConsoleText.Describe(variable.Field)}, default {ConsoleText.Format(variable.Field, variable.Default)}{(variable.IsSet(_world) ? ", set here" : "")}");
                if (variable.Description.Length > 0) print($"  {variable.Description}");
                return;
            }
            var value = ConsoleText.Parse(variable.Field, rest)
                ?? throw new ArgumentException($"{variable.Id} takes {ConsoleText.Describe(variable.Field)}, not \"{Join(rest)}\".");
            variable.Set(_world, value);
            print(Holds(variable));
        }
        else if (_commands.TryGetValue(name, out var command))
        {
            command.Run(new ConsoleCall(_world, Arguments(command, rest), print));
        }
        else
        {
            var close = RegistryRules.Closest(name, Names);
            throw new ArgumentException($"There is no \"{name}\". " +
                (close.Count > 0 ? $"Did you mean {string.Join(", ", close)}?" : "\"help <text>\" lists the names that contain a text."));
        }
    }

    private IEnumerable<string> Names => [.. BuiltIn.Select(static b => b.Name), .. _variables.Keys, .. _commands.Keys];

    private string Holds(ConsoleVariable variable) => $"{variable.Id} = {ConsoleText.Format(variable.Field, variable.Read(_world))}";

    private static string Join(ReadOnlySpan<ConsoleText.Token> words)
    {
        var texts = new string[words.Length];
        for (var i = 0; i < texts.Length; i++) texts[i] = words[i].Text;
        return string.Join(' ', texts);
    }

    private static object[] Arguments(ConsoleCommand command, ReadOnlySpan<ConsoleText.Token> words)
    {
        var parameters = command.Parameters;
        if (words.Length != parameters.Sum(static p => ConsoleText.Words(p.Field)))
        {
            throw new ArgumentException(parameters.Count == 0
                ? $"{command.Id} takes nothing."
                : $"{command.Id} takes: {string.Join(", ", parameters.Select(static p => $"{p.Name} ({ConsoleText.Describe(p.Field)})"))}.");
        }
        var arguments = new object[parameters.Count];
        for (var i = 0; i < arguments.Length; i++)
        {
            var (name, field) = parameters[i];
            var own = words[..ConsoleText.Words(field)];
            words = words[own.Length..];
            arguments[i] = ConsoleText.Parse(field, own)
                ?? throw new ArgumentException($"{command.Id}: {name} takes {ConsoleText.Describe(field)}, not \"{Join(own)}\".");
        }
        return arguments;
    }

    private void Reset(ReadOnlySpan<ConsoleText.Token> words, Action<string> print)
    {
        if (words.Length != 1) throw new ArgumentException("reset takes the name of a variable, or all.");
        ConsoleVariable[] some;
        if (Is(words[0], "all")) some = [.. _variables.Values.Where(v => v.IsSet(_world))];
        else if (_variables.TryGetValue(words[0].Text, out var one)) some = [one];
        else throw new ArgumentException($"There is no variable \"{words[0].Text}\".");
        var failed = new List<string>();
        foreach (var variable in some)
        {
            try
            {
                variable.Reset(_world);
                print(Holds(variable));
            }
            catch (Exception ex)
            {
                failed.Add($"{variable.Id}: {ex.Message}");
            }
        }
        if (some.Length == 0) print("Nothing is set here.");
        if (failed.Count > 0) throw new InvalidOperationException(string.Join(" ", failed));
    }

    private void Help(string? text, Action<string> print)
    {
        if (text is null)
        {
            print("A name alone tells its value; a name and a value set it. \";\" parts commands. Tab completes.");
            foreach (var (_, usage, description) in BuiltIn) print($"{usage}   {description}");
            print($"{_variables.Count} variables, {_commands.Count} commands.");
            return;
        }
        var lines = _variables.Values
            .Select(v => (v.Id, Line: $"{v.Id} = {Shown(v)}   {What(v)}"))
            .Concat(_commands.Values.Select(static c => (c.Id, Line: $"{$"{c.Id} {Usage(c)}".TrimEnd()}   {c.Description}")))
            .Where(entry => entry.Id.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static entry => entry.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (lines.Length == 0) throw new ArgumentException($"No name contains \"{text}\".");
        foreach (var (_, line) in lines) print(line);
    }
}

/// <summary>Adds the Dev Console to an App, which <c>`</c> opens and closes.</summary>
public static class DevConsolePlugin
{
    public const string InputSystemId = "icicle.console.input";

    // Also in a game that is stopped or being edited.
    private static readonly SystemDefinition InputSystem = SystemDefinition.Define(
        InputSystemId,
        on: CoreSchedules.First,
        @in: [HostInputPlugin.ConsumeFirstSetId],
        after: [HostInputPlugin.DrainSystemId],
        edit: EditPolicy.Run,
        pinned: true,
        local: true,
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: static ctx => ctx.World.GetObjectResource(DevConsole.Resource)!.Step(ctx.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!));

    private static readonly ConsoleVariable TimeScale = new(
        "app.timeScale", FieldSchema.F32.Default(1f).Bounds(min: 0), "How fast the game runs.",
        static world => (float)Clock(world).Scale, static (world, value) => Clock(world).Scale = (float)value);

    private static readonly ConsoleVariable Paused = new(
        "app.paused", FieldSchema.Bool, "Stops the game; its menus still run.",
        static world => Clock(world).Paused, static (world, value) => Clock(world).Paused = (bool)value);

    private static readonly InspectionMethodDefinition RunMethod = InspectionMethodDefinition.DefineSync(
        "console.run",
        "Runs a line of the Dev Console and returns what it said. \"help <text>\" lists the variables and commands whose names contain a text.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["line"] = JsonSchemaValidator.StringSchema() }, ["line"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            ctx.App.History?.RequirePresent();
            return new JsonObject
            {
                ["lines"] = new JsonArray([.. ctx.App.World.GetObjectResource(DevConsole.Resource)!.Run(p.String("line"))
                    .Select(static line => (JsonNode)new JsonObject { ["text"] = line.Text, ["error"] = line.IsError })]),
            };
        });

    private static readonly InspectionMethodDefinition OpenMethod = InspectionMethodDefinition.DefineSync(
        "console.open",
        "Opens the Dev Console in window, where it takes the keyboard, or closes it when window is null.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["window"] = WindowSchema() }, ["window"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            ctx.App.World.GetObjectResource(DevConsole.Resource)!.Open(p.StringOrNull("window"));
            return new JsonObject();
        });

    private static readonly InspectionMethodDefinition StateMethod = InspectionMethodDefinition.DefineSync(
        "console.state",
        "Tells the window in which the Dev Console is open, or null while it is closed.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["window"] = WindowSchema() }, ["window"]),
        static (_, ctx) => new JsonObject { ["window"] = ctx.App.World.GetObjectResource(DevConsole.Resource)!.Window });

    private static JsonObject WindowSchema() => new() { ["type"] = new JsonArray("string", "null") };

    public static PluginDefinition Instance { get; } = new(
        "icicle.devConsole",
        requires: [HostInputPlugin.Instance],
        register: [DevConsole.Resource, InputSystem, RunMethod, OpenMethod, StateMethod, TimeScale, Paused],
        startSync: static (ctx, _) => ctx.World.InsertObjectResource(DevConsole.Resource, new DevConsole(ctx.World, ctx.Registry, ctx.Host.Input)));

    private static GameClock Clock(World world) => world.GetObjectResource<GameClock>(CoreResources.Clock)!;
}
