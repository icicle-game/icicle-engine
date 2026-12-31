using Icicle.Editor.I18n;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Editor.Commands;

/// <summary>Default shortcut binding for an Editor command.</summary>
public sealed record DefaultBinding(
    ImmutableArray<string> Keys,
    string? When = null,
    bool Repeat = false);

/// <summary>Effective command binding evaluated during shortcut resolution and conflict checks.</summary>
public sealed record KeyBinding(
    string Id,
    ImmutableArray<string> Keys,
    string? When = null,
    bool User = false);

/// <summary>Two commands bound to the same chord whose When Clauses can both hold.</summary>
public sealed record KeymapConflict(string Chord, string FirstId, string SecondId);

public enum KeymapProblemKind
{
    UnknownCommand,
    BadShortcut,
}

public sealed record KeymapProblem(KeymapProblemKind Kind, string Id, string? Chord = null);

public sealed record KeymapReadResult(
    IReadOnlyDictionary<string, ImmutableArray<string>> Bindings,
    ImmutableArray<KeymapProblem> Problems);

/// <summary>Canonical chord parsing, all default Editor bindings, <c>keymap.toml</c> reading, and conflict detection.</summary>
public static partial class Keymap
{
    private const string EntityWhen = "focusedPanel == 'viewport' || focusedPanel == 'hierarchy'";
    private const string ViewportWhen = "focusedPanel == 'viewport' && !flying";

    private static readonly string[] Modifiers = ["Ctrl", "Alt", "Shift", "Meta"];

    private static readonly FrozenDictionary<string, string> KeyByLower = BuildKeyNames();

    [GeneratedRegex(@"focusedPanel\s*==\s*'([^']*)'", RegexOptions.CultureInvariant)]
    private static partial Regex FocusedPanelRegex();

    /// <summary>All default Editor command shortcut bindings keyed by command id.</summary>
    public static readonly FrozenDictionary<string, DefaultBinding> DefaultBindings = BuildDefaultBindings();

    /// <summary>
    /// Normalizes a shortcut into canonical <c>[Ctrl+][Alt+][Shift+][Meta+]&lt;Key&gt;</c> or lone <c>Alt</c>.
    /// Returns <see langword="null"/> for malformed chords (including <c>Ctrl++</c> and duplicate modifiers).
    /// </summary>
    public static string? ParseChord(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var parts = text.Split('+');
        foreach (var part in parts)
        {
            if (part.Length == 0) return null;
        }
        if (parts.Length == 1 && string.Equals(parts[0], "alt", StringComparison.OrdinalIgnoreCase))
            return "Alt";

        if (!KeyByLower.TryGetValue(parts[^1].ToLowerInvariant(), out var key))
            return null;

        var held = new bool[Modifiers.Length];
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var modIndex = -1;
            for (var m = 0; m < Modifiers.Length; m++)
            {
                if (string.Equals(Modifiers[m], parts[i], StringComparison.OrdinalIgnoreCase))
                {
                    modIndex = m;
                    break;
                }
            }
            if (modIndex < 0 || held[modIndex]) return null;
            held[modIndex] = true;
        }

        var ordered = new List<string>(Modifiers.Length + 1);
        for (var m = 0; m < Modifiers.Length; m++)
        {
            if (held[m]) ordered.Add(Modifiers[m]);
        }
        ordered.Add(key);
        return string.Join('+', ordered);
    }

    /// <summary>Detects pairs of commands sharing a chord that are both global or name a common focused panel.</summary>
    public static ImmutableArray<KeymapConflict> FindConflicts(IEnumerable<KeyBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        var byChord = new Dictionary<string, List<KeyBinding>>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            foreach (var chord in binding.Keys)
            {
                if (!byChord.TryGetValue(chord, out var list))
                {
                    list = [];
                    byChord[chord] = list;
                }
                list.Add(binding);
            }
        }

        var conflicts = ImmutableArray.CreateBuilder<KeymapConflict>();
        foreach (var (chord, list) in byChord)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var pa = PanelsOf(list[i].When);
                for (var j = i + 1; j < list.Count; j++)
                {
                    var pb = PanelsOf(list[j].When);
                    var overlaps = pa.Count == 0
                        ? pb.Count == 0
                        : pa.Any(p => pb.Contains(p, StringComparer.Ordinal));
                    if (overlaps)
                        conflicts.Add(new KeymapConflict(chord, list[i].Id, list[j].Id));
                }
            }
        }
        return conflicts.ToImmutable();
    }

    /// <summary>Parses user overrides from <c>keymap.toml</c>'s <c>[bindings]</c> table.</summary>
    public static KeymapReadResult ReadKeymap(JsonObject doc, Func<string, bool> isCommand)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(isCommand);

        var bindings = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);
        var problems = ImmutableArray.CreateBuilder<KeymapProblem>();
        if (doc["bindings"] is not JsonObject table)
            return new KeymapReadResult(bindings, []);

        foreach (var (id, value) in table)
        {
            if (!isCommand(id))
            {
                problems.Add(new KeymapProblem(KeymapProblemKind.UnknownCommand, id));
                continue;
            }
            if (value is not JsonArray arr)
            {
                problems.Add(new KeymapProblem(KeymapProblemKind.BadShortcut, id, JsonNodeHelpers.AsDisplayString(value)));
                continue;
            }
            var keys = ImmutableArray.CreateBuilder<string>(arr.Count);
            foreach (var item in arr)
            {
                var parsed = JsonNodeHelpers.TryGetString(item, out var raw) ? ParseChord(raw) : null;
                if (parsed is null)
                    problems.Add(new KeymapProblem(KeymapProblemKind.BadShortcut, id, JsonNodeHelpers.AsDisplayString(item)));
                else
                    keys.Add(parsed);
            }
            if (keys.Count > 0 || arr.Count == 0)
                bindings[id] = keys.ToImmutable();
        }

        return new KeymapReadResult(bindings, problems.ToImmutable());
    }

    /// <summary>Parses <c>keymap.toml</c> text and validates its <c>[bindings]</c> table.</summary>
    public static KeymapReadResult ReadKeymapToml(string toml, Func<string, bool> isCommand) =>
        ReadKeymap(TomlCodec.Parse(toml), isCommand);

    private static List<string> PanelsOf(string? when)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(when)) return result;
        foreach (Match match in FocusedPanelRegex().Matches(when))
            result.Add(match.Groups[1].Value);
        return result;
    }

    private static FrozenDictionary<string, string> BuildKeyNames()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string name) => map[name.ToLowerInvariant()] = name;

        for (var c = 'A'; c <= 'Z'; c++) Add(c.ToString());
        for (var c = '0'; c <= '9'; c++) Add(c.ToString());
        for (var i = 1; i <= 24; i++) Add($"F{i}");
        foreach (var k in new[]
        {
            "Enter", "Escape", "Space", "Tab", "Backspace", "Delete", "Insert", "Home", "End",
            "PageUp", "PageDown", "Up", "Down", "Left", "Right", "ContextMenu",
            "NumpadAdd", "NumpadSubtract", "NumpadDecimal",
        })
        {
            Add(k);
        }
        for (var i = 0; i < 10; i++) Add($"Numpad{i}");
        foreach (var c in "=-[];',./\\`") Add(c.ToString());

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static FrozenDictionary<string, DefaultBinding> BuildDefaultBindings()
    {
        static string Panel(string id) => $"focusedPanel == '{id}'";
        var d = new Dictionary<string, DefaultBinding>(96, StringComparer.Ordinal)
        {
            // Global.
            ["palette.open"] = new(["Ctrl+K", "Ctrl+Shift+P"]),
            ["assets.quick-open"] = new(["Ctrl+P"], When: "projectOpen"),
            ["menu.open"] = new(["Alt", "F10"]),
            ["settings.open"] = new(["Ctrl+,"]),
            ["keymap.open"] = new(["F1"]),
            ["app.quit"] = new(["Ctrl+Q"]),
            ["project.open"] = new(["Ctrl+O"]),
            ["scene.save"] = new(["Ctrl+S"], When: "sceneOpen"),
            ["scene.save-as"] = new(["Ctrl+Shift+S"], When: "sceneOpen"),
            ["edit.undo"] = new(["Ctrl+Z"], When: "!textInputFocus", Repeat: true),
            ["edit.redo"] = new(["Ctrl+Shift+Z", "Ctrl+Y"], When: "!textInputFocus", Repeat: true),
            ["play.toggle"] = new(["F5"]),
            ["play.pause"] = new(["F7"]),
            ["play.step"] = new(["F8"], Repeat: true),
            ["play.step-back"] = new([","], When: "playState == 'paused' && !textInputFocus", Repeat: true),
            ["play.step-forward"] = new(["."], When: "playState == 'paused' && !textInputFocus", Repeat: true),
            ["entity.create-empty"] = new(["Ctrl+N"], When: "sceneOpen"),
            ["view.zoom-in"] = new(["Ctrl+=", "Ctrl+Shift+=", "Ctrl+NumpadAdd"]),
            ["view.zoom-out"] = new(["Ctrl+-", "Ctrl+NumpadSubtract"]),
            ["view.zoom-reset"] = new(["Ctrl+0"]),
            ["window.toggle-fullscreen"] = new(["F11"]),
            ["dock.toggle-maximize"] = new(["Shift+Space"], When: "!textInputFocus"),
            ["dock.close-tab"] = new(["Ctrl+W"]),
            ["dock.next-tab"] = new(["Ctrl+PageDown", "Ctrl+Tab"]),
            ["dock.previous-tab"] = new(["Ctrl+PageUp", "Ctrl+Shift+Tab"]),
            ["panel.focus-next"] = new(["F6"]),
            ["panel.focus-previous"] = new(["Shift+F6"]),
        };

        string[] shortcutPanels =
        [
            "hierarchy",
            "viewport",
            "game",
            "inspector",
            "assets",
            "console",
            "timeline",
            "vfx-graph",
            "theme-editor",
        ];
        for (var i = 0; i < shortcutPanels.Length; i++)
            d[$"panel.focus.{shortcutPanels[i]}"] = new([$"Ctrl+{i + 1}"]);

        // Entities, in Viewport and Hierarchy.
        d["entity.delete"] = new(["Delete"], When: EntityWhen);
        d["entity.duplicate"] = new(["Ctrl+D"], When: EntityWhen);
        d["entity.copy"] = new(["Ctrl+C"], When: EntityWhen);
        d["entity.paste"] = new(["Ctrl+V"], When: EntityWhen);
        d["entity.rename"] = new(["F2"], When: EntityWhen);
        d["entity.create-child"] = new(["Ctrl+Shift+N"], When: $"({EntityWhen}) && selectionCount > 0");
        d["entity.group"] = new(["Ctrl+G"], When: EntityWhen);
        d["entity.move-to-view"] = new(["Ctrl+Shift+F"], When: $"({EntityWhen}) && selectionCount > 0");
        d["entity.move-up"] = new(["Alt+Up"], When: EntityWhen, Repeat: true);
        d["entity.move-down"] = new(["Alt+Down"], When: EntityWhen, Repeat: true);
        d["selection.all"] = new(["Ctrl+A"], When: EntityWhen);
        d["selection.invert"] = new(["Ctrl+I"], When: EntityWhen);
        d["selection.none"] = new(["Alt+A", "Escape"], When: EntityWhen);

        // Viewport.
        d["tool.select"] = new(["Q"], When: ViewportWhen);
        d["tool.move"] = new(["W"], When: ViewportWhen);
        d["tool.rotate"] = new(["E"], When: ViewportWhen);
        d["tool.scale"] = new(["R"], When: ViewportWhen);
        d["viewport.brush-smaller"] = new(["["], When: ViewportWhen, Repeat: true);
        d["viewport.brush-larger"] = new(["]"], When: ViewportWhen, Repeat: true);
        d["viewport.toggle-space"] = new(["X"], When: ViewportWhen);
        d["viewport.frame-selection"] = new(["F"], When: $"{ViewportWhen} && selectionCount > 0");
        d["viewport.frame-all"] = new(["Shift+F"], When: ViewportWhen);
        d["entity.add-menu"] = new(["Shift+A"], When: ViewportWhen);
        d["viewport.view-top"] = new(["Numpad7"], When: ViewportWhen);
        d["viewport.view-bottom"] = new(["Ctrl+Numpad7"], When: ViewportWhen);
        d["viewport.view-front"] = new(["Numpad1"], When: ViewportWhen);
        d["viewport.view-back"] = new(["Ctrl+Numpad1"], When: ViewportWhen);
        d["viewport.view-right"] = new(["Numpad3"], When: ViewportWhen);
        d["viewport.view-left"] = new(["Ctrl+Numpad3"], When: ViewportWhen);
        d["viewport.toggle-projection"] = new(["Numpad5"], When: ViewportWhen);
        d["viewport.dev-console"] = new(["`", "Shift+`"], When: ViewportWhen);
        d["game.dev-console"] = new(["`", "Shift+`"], When: Panel("game"));

        // Panels.
        d["hierarchy.filter"] = new(["Ctrl+F"], When: Panel("hierarchy"));
        d["inspector.copy-value"] = new(["Ctrl+C"], When: Panel("inspector"));
        d["inspector.paste-value"] = new(["Ctrl+V"], When: Panel("inspector"));
        d["assets.open"] = new(["Enter"], When: Panel("assets"));
        d["assets.rename"] = new(["F2"], When: Panel("assets"));
        d["assets.delete"] = new(["Delete"], When: Panel("assets"));
        d["assets.duplicate"] = new(["Ctrl+D"], When: Panel("assets"));
        d["assets.copy-path"] = new(["Ctrl+C"], When: Panel("assets"));
        d["assets.parent-folder"] = new(["Alt+Up", "Backspace"], When: Panel("assets"));
        d["assets.back"] = new(["Alt+Left"], When: Panel("assets"));
        d["assets.forward"] = new(["Alt+Right"], When: Panel("assets"));
        d["assets.new-folder"] = new(["Ctrl+Shift+N"], When: Panel("assets"));
        d["assets.filter"] = new(["Ctrl+F"], When: Panel("assets"));
        d["console.filter"] = new(["Ctrl+F"], When: Panel("console"));
        d["console.clear"] = new(["Ctrl+L"], When: Panel("console"));
        d["console.copy"] = new(["Ctrl+C"], When: Panel("console"));
        d["console.select-all"] = new(["Ctrl+A"], When: $"{Panel("console")} && !textInputFocus");
        d["timeline.toggle-playback"] = new(["Space"], When: Panel("timeline"));
        d["timeline.previous-frame"] = new(["Left"], When: Panel("timeline"), Repeat: true);
        d["timeline.next-frame"] = new(["Right"], When: Panel("timeline"), Repeat: true);
        d["timeline.back-ten-frames"] = new(["Shift+Left"], When: Panel("timeline"), Repeat: true);
        d["timeline.forward-ten-frames"] = new(["Shift+Right"], When: Panel("timeline"), Repeat: true);
        d["timeline.first-frame"] = new(["Home"], When: Panel("timeline"));
        d["timeline.last-frame"] = new(["End"], When: Panel("timeline"));
        d["timeline.previous-key"] = new(["Up"], When: Panel("timeline"));
        d["timeline.next-key"] = new(["Down"], When: Panel("timeline"));
        d["timeline.frame-all"] = new(["F"], When: Panel("timeline"));
        d["timeline.delete"] = new(["Delete"], When: Panel("timeline"));
        d["timeline.duplicate"] = new(["Ctrl+D"], When: Panel("timeline"));
        d["vfx.add-node"] = new(["Tab"], When: Panel("vfx-graph"));
        d["vfx.delete"] = new(["Delete"], When: Panel("vfx-graph"));
        d["vfx.frame-all"] = new(["F"], When: Panel("vfx-graph"));
        d["animgraph.add-state"] = new(["Tab"], When: Panel("anim-graph"));
        d["animgraph.delete"] = new(["Delete"], When: Panel("anim-graph"));
        d["animgraph.frame-all"] = new(["F"], When: Panel("anim-graph"));

        return d.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

/// <summary>Two-stage shortcut resolver: yields when <c>inputToGame</c> is true, prefers panel stage over global, user over default.</summary>
public static class ShortcutResolver
{
    /// <summary>Resolves <paramref name="chord"/> within one dispatch stage (<paramref name="panelStage"/> true = panel, false = global).</summary>
    public static string? Resolve(
        IEnumerable<KeyBinding> bindings,
        string chord,
        IReadOnlyDictionary<string, ContextValue> keys,
        bool panelStage)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.TryGetValue(ContextKeyNames.InputToGame, out var toGame) &&
            toGame.Kind == ContextValueKind.Boolean && toGame.BoolValue)
        {
            return null;
        }

        string? firstDefault = null;
        foreach (var b in bindings)
        {
            if (!b.Keys.Contains(chord, StringComparer.Ordinal)) continue;
            var isPanelBinding = b.When is not null && b.When.Contains(ContextKeyNames.FocusedPanel, StringComparison.Ordinal);
            if (isPanelBinding != panelStage) continue;
            if (!WhenClause.Holds(b.When, keys)) continue;
            if (b.User) return b.Id;
            firstDefault ??= b.Id;
        }
        return firstDefault;
    }

    /// <summary>Resolves <paramref name="chord"/> within one dispatch stage against a struct snapshot without dictionary allocation.</summary>
    public static string? Resolve(
        IEnumerable<KeyBinding> bindings,
        string chord,
        in EditorContextSnapshot snapshot,
        bool panelStage)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (snapshot.InputToGame)
            return null;

        string? firstDefault = null;
        foreach (var b in bindings)
        {
            if (!b.Keys.Contains(chord, StringComparer.Ordinal)) continue;
            var isPanelBinding = b.When is not null && b.When.Contains(ContextKeyNames.FocusedPanel, StringComparison.Ordinal);
            if (isPanelBinding != panelStage) continue;
            if (!WhenClause.Holds(b.When, in snapshot)) continue;
            if (b.User) return b.Id;
            firstDefault ??= b.Id;
        }
        return firstDefault;
    }

    /// <summary>Runs both dispatch stages in order: panel stage first, then global stage.</summary>
    public static string? ResolveTwoStage(
        IReadOnlyList<KeyBinding> bindings,
        string chord,
        IReadOnlyDictionary<string, ContextValue> keys) =>
        Resolve(bindings, chord, keys, panelStage: true) ??
        Resolve(bindings, chord, keys, panelStage: false);

    /// <summary>Runs both dispatch stages in order against a struct snapshot without dictionary allocation.</summary>
    public static string? ResolveTwoStage(
        IReadOnlyList<KeyBinding> bindings,
        string chord,
        in EditorContextSnapshot snapshot) =>
        Resolve(bindings, chord, in snapshot, panelStage: true) ??
        Resolve(bindings, chord, in snapshot, panelStage: false);
}

/// <summary>Manages effective shortcuts over an <see cref="EditorCommandRegistry"/> and optional <c>keymap.toml</c> overrides.</summary>
public sealed class ShortcutManager
{
    private readonly EditorCommandRegistry _registry;
    private readonly IUserPreferenceStore? _preferences;
    private readonly Func<IReadOnlyDictionary<string, ContextValue>> _contextKeys;
    private readonly Func<EditorContextSnapshot>? _contextSnapshot;
    private readonly Action<EditorToast>? _toast;
    private readonly Action<Func<I18n.MessageCatalog, string>>? _warn;
    private readonly Action? _rebuild;

    private Dictionary<string, ImmutableArray<string>> _user = new(StringComparer.Ordinal);
    private HashSet<string> _toldProblems = new(StringComparer.Ordinal);
    private HashSet<string> _toldConflicts = new(StringComparer.Ordinal);

    public ShortcutManager(
        EditorCommandRegistry registry,
        Func<IReadOnlyDictionary<string, ContextValue>> contextKeys,
        IUserPreferenceStore? preferences = null,
        Action<EditorToast>? toast = null,
        Action<Func<I18n.MessageCatalog, string>>? warn = null,
        Action? rebuild = null,
        Func<EditorContextSnapshot>? contextSnapshot = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _contextKeys = contextKeys ?? throw new ArgumentNullException(nameof(contextKeys));
        _contextSnapshot = contextSnapshot;
        _preferences = preferences;
        _toast = toast;
        _warn = warn;
        _rebuild = rebuild;
    }

    public ImmutableArray<string> KeysOf(EditorCommand command) =>
        _user.TryGetValue(command.Id, out var custom) ? custom : command.Keys;

    public bool IsRebound(string id) => _user.ContainsKey(id);

    public ImmutableArray<KeyBinding> EffectiveBindings()
    {
        var list = _registry.List();
        var builder = ImmutableArray.CreateBuilder<KeyBinding>(list.Count);
        foreach (var cmd in list)
            builder.Add(new KeyBinding(cmd.Id, KeysOf(cmd), cmd.When, IsRebound(cmd.Id)));
        return builder.MoveToImmutable();
    }

    public async Task LoadAsync()
    {
        JsonObject doc;
        try
        {
            doc = _preferences is not null
                ? await _preferences.ReadSettingsAsync(PreferenceFile.Keymap)
                : new JsonObject();
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpectedParseOrIo("keymap.load", ex);
            doc = new JsonObject();
        }
        ApplyKeymapDoc(doc);
    }

    public void ApplyKeymapDoc(JsonObject doc)
    {
        var read = Keymap.ReadKeymap(doc, id => _registry.Get(id) is not null);
        _user = new Dictionary<string, ImmutableArray<string>>(read.Bindings, StringComparer.Ordinal);

        var nextTold = new HashSet<string>(StringComparer.Ordinal);
        foreach (var problem in read.Problems)
        {
            var sig = $"{problem.Kind}:{problem.Id}:{problem.Chord}";
            nextTold.Add(sig);
            if (!_toldProblems.Add(sig)) continue;
            _toast?.Invoke(new EditorToast(
                ToastKind.Warning,
                m => problem.Kind == KeymapProblemKind.UnknownCommand
                    ? m.Format(I18nKeys.SettingsKeymapUnknownCommand, ("id", problem.Id))
                    : m.Format(I18nKeys.SettingsKeymapBadShortcut, ("id", problem.Id), ("chord", problem.Chord ?? string.Empty))));
        }
        _toldProblems = nextTold;
        WarnConflicts();
    }

    public bool Run(string chord, bool panelStage, bool repeat)
    {
        string? id;
        if (_contextSnapshot is not null)
        {
            var snapshot = _contextSnapshot();
            id = ShortcutResolver.Resolve(EffectiveBindings(), chord, in snapshot, panelStage);
        }
        else
        {
            id = ShortcutResolver.Resolve(EffectiveBindings(), chord, _contextKeys(), panelStage);
        }
        if (id is null) return false;
        var cmd = _registry.Get(id);
        if (repeat && cmd?.Repeat != true) return true;
        EditorAsync.Track(_registry.RunAsync(id, null, CommandSource.Key, interactive: true), $"cmd:{id}");
        return true;
    }

    public void RegisterCommands()
    {
        _registry.Register(new EditorCommand(
            Id: "keymap.set",
            Title: static m => m.Get(I18nKeys.CommandsKeymapSet),
            Run: async (_, args) =>
            {
                var obj = (JsonObject)args!;
                var id = obj["command"]!.GetValue<string>();
                var keysArr = (JsonArray)obj["keys"]!;
                var normalized = ImmutableArray.CreateBuilder<string>(keysArr.Count);
                foreach (var item in keysArr)
                    normalized.Add(Keymap.ParseChord(item!.GetValue<string>())!);
                await WriteBindingAsync(id, normalized.MoveToImmutable());
                return null;
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["command"] = JsonSchemaValidator.StringSchema(),
                    ["keys"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
                },
                required: ["command", "keys"]),
            CustomArgsValidator = args =>
            {
                if (args is not JsonObject obj) return null;
                if (JsonNodeHelpers.TryGetString(obj["command"], out var id) && _registry.Get(id) is null)
                    return new SchemaMismatch("args.command", $"must be an Editor Command id that editor.commands lists, not \"{id}\"");
                if (obj["keys"] is JsonArray arr)
                {
                    for (var i = 0; i < arr.Count; i++)
                    {
                        if (JsonNodeHelpers.TryGetString(arr[i], out var written) && Keymap.ParseChord(written) is null)
                            return new SchemaMismatch($"args.keys[{i}]", $"must be a Shortcut written as [Ctrl+][Alt+][Shift+][Meta+]<Key>, not \"{written}\"");
                    }
                }
                return null;
            },
        });

        _registry.Register(new EditorCommand(
            Id: "keymap.reset",
            Title: static m => m.Get(I18nKeys.CommandsKeymapReset),
            Run: async (_, args) =>
            {
                var obj = args as JsonObject;
                if (obj is not null && JsonNodeHelpers.TryGetString(obj["command"], out var single))
                {
                    await WriteBindingAsync(single, null);
                }
                else
                {
                    foreach (var id in _user.Keys.ToArray())
                        await WriteBindingAsync(id, null);
                }
                return null;
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["command"] = JsonSchemaValidator.StringSchema() }),
            CustomArgsValidator = args =>
            {
                if (args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["command"], out var id) && _registry.Get(id) is null)
                    return new SchemaMismatch("args.command", $"must be an Editor Command id that editor.commands lists, not \"{id}\"");
                return null;
            },
        });
    }

    private async Task WriteBindingAsync(string id, ImmutableArray<string>? keys)
    {
        if (keys is { } k)
            _user[id] = k;
        else
            _user.Remove(id);
        _rebuild?.Invoke();
        if (_preferences is not null)
        {
            JsonNode? node = keys is { } list ? JsonUtil.StringArray(list) : null;
            await _preferences.WriteSettingAsync("bindings", id, node, PreferenceFile.Keymap);
        }
    }

    private void WarnConflicts()
    {
        var next = new HashSet<string>(StringComparer.Ordinal);
        foreach (var conflict in Keymap.FindConflicts(EffectiveBindings()))
        {
            var sig = $"{conflict.Chord} {conflict.FirstId} {conflict.SecondId}";
            next.Add(sig);
            if (!_toldConflicts.Add(sig)) continue;
            var firstCmd = _registry.Get(conflict.FirstId);
            var secondCmd = _registry.Get(conflict.SecondId);
            _warn?.Invoke(m => m.Format(
                I18nKeys.SettingsKeymapConflictWarning,
                ("chord", conflict.Chord),
                ("first", $"{firstCmd?.Title(m) ?? conflict.FirstId} ({conflict.FirstId})"),
                ("second", $"{secondCmd?.Title(m) ?? conflict.SecondId} ({conflict.SecondId})")));
        }
        _toldConflicts = next;
    }
}
