using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using SchemaField = Icicle.Editor.Inspector.SchemaField;

namespace Icicle.Editor.Settings;

/// <summary>Configuration for <see cref="ProjectSettingsModal"/>.</summary>
public sealed record ProjectSettingsOptions(
    EditorCommandRegistry Registry,
    AppSession Main,
    GameCode Code,
    Func<bool> ProjectOpen,
    Func<UiSurface?> Surface,
    Action Rebuild,
    Func<UiText, double?>? Measure = null);

/// <summary>
/// The settings of the open Project. Its Plugins page turns the Optional Plugins of the engine and of the Game on and off and
/// sets their options. A change goes into <c>project.icicle</c> and rebuilds the Game, or does neither when that fails.
/// </summary>
public sealed class ProjectSettingsModal
{
    private const string PluginsPage = "plugins";
    private const string SetPluginsCommand = "project.set-plugins";
    private const double OptionsWidth = 360.0;

    /// <summary>What the Host tells of one Optional Plugin.</summary>
    /// <param name="OptionsFrom">The Plugin whose code sets its options, empty for the Game's own; null when the Project does.</param>
    private sealed record PluginRow(string Id, bool OfGame, string? Summary, JsonObject? Schema, IReadOnlyList<string> Needs, bool GameNeedsIt, IReadOnlyList<string> UsedBy, string? OptionsFrom);

    private readonly ProjectSettingsOptions _options;
    private readonly EditorFields _fields;
    private readonly HashSet<string> _showsFiles = new(StringComparer.Ordinal);
    private bool _open;
    private IReadOnlyList<PluginRow> _rows = [];
    private JsonObject _content = [];
    private string? _problem;
    // What the user asked for and the Project does not have yet.
    private JsonObject? _wanted;
    private bool _applying;
    // The Plugin whose switch was pressed in vain: it waits for a yes to what else it turns on, or says what keeps it on.
    private string? _asking;
    private (string Option, JsonNode? Value)? _dragged;

    public ProjectSettingsModal(ProjectSettingsOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _fields = new EditorFields(new FieldsOptions(
            Rebuild: options.Rebuild,
            Surface: options.Surface,
            Measure: options.Measure,
            ResizableLabels: true));
        options.Main.OnReplaced(() =>
        {
            if (_open && !_applying) EditorAsync.Track(ReadAsync(), "project_settings.read");
        });
    }

    public bool IsOpen => _open;

    /// <summary>Takes an open question or a refusal back, or else closes the window.</summary>
    public void Cancel()
    {
        if (_asking is null) Close();
        _asking = null;
        _options.Rebuild();
    }

    private void Close()
    {
        _open = false;
        _asking = null;
        _dragged = null;
        _options.Rebuild();
    }

    /// <summary>Registers <c>project.settings</c> and <c>project.set-plugins</c>.</summary>
    public void Register(EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new EditorCommand(
            Id: "project.settings",
            Title: static m => m.Get(I18nKeys.CommandsProjectSettings),
            Run: async (_, _) =>
            {
                (_open, _rows, _problem) = (true, [], null);
                _showsFiles.Clear();
                await ReadAsync();
                return null;
            })
        {
            Icon = IconName.Settings,
            Enabled = _ => _options.ProjectOpen() ? null : static m => m.Get(I18nKeys.CommandsRequiresProject),
        });

        registry.Register(new EditorCommand(
            Id: SetPluginsCommand,
            Title: static m => m.Get(I18nKeys.CommandsProjectSetPlugins),
            Run: async (ctx, args) =>
            {
                var next = (JsonObject)args!["plugins"]!;
                var previous = await _options.Code.SetPluginsAsync(next);
                ctx.Group.Record(UndoWrite.FromAction(new PluginsChange(this, previous, next)));
                ctx.Status(static m => m.Get(I18nKeys.CommandsPluginsChanged));
                return new JsonObject { ["previous"] = previous.DeepClone() };
            })
        {
            Palette = false,
            ParamsSchema = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("plugins"),
                ["properties"] = new JsonObject { ["plugins"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "object" } } },
                ["additionalProperties"] = false,
            },
            Enabled = _ => _options.Code.Refused(),
        });
    }

    /// <summary>One change of the tables of <c>project.icicle</c>.</summary>
    private sealed class PluginsChange(ProjectSettingsModal owner, JsonObject before, JsonObject after) : IUndoAction
    {
        public Task UndoAsync(bool force) => owner.PutAsync(after, before, force);
        public Task RedoAsync(bool force) => owner.PutAsync(before, after, force);
    }

    private async Task PutAsync(JsonObject expected, JsonObject next, bool force)
    {
        if (!force && !JsonNode.DeepEquals((await PluginsAsync())["content"], expected))
            throw IcicleError.Conflict("plugins", $"of {ProjectManifestCodec.FileName} changed since");
        await _options.Code.SetPluginsAsync(next, stepping: true);
        if (_open) await ReadAsync();
    }

    private async Task<JsonObject> PluginsAsync() => (JsonObject)(await _options.Main.CallAsync("host.plugins", new JsonObject()))!;

    private async Task ReadAsync()
    {
        try
        {
            var read = await PluginsAsync();
            var game = read["game"]!.GetValue<string>();
            _rows = [.. read["plugins"]!.AsArray().Select(row => new PluginRow(
                row!["id"]!.GetValue<string>(),
                row["group"]!.GetValue<string>() == "game",
                row["summary"]?.GetValue<string>(),
                row["schema"] as JsonObject,
                JsonNodeHelpers.Strings(row["needs"]),
                JsonNodeHelpers.Strings(row["neededBy"]).Contains(game),
                JsonNodeHelpers.Strings(row["usedBy"]),
                row["configuredBy"]?.GetValue<string>() is { } by ? by == game ? "" : by : null))];
            _content = (JsonObject)read["content"]!.DeepClone();
            _problem = null;
        }
        catch (Exception ex)
        {
            _problem = ex.Message;
        }
        _options.Rebuild();
    }

    // What is shown: what the user asked for, also while the Game is still being rebuilt with it.
    private JsonObject Shown => _wanted ?? _content;

    private void Change(Action<JsonObject> change)
    {
        var next = (JsonObject)Shown.DeepClone();
        change(next);
        (_wanted, _asking) = (next, null);
        _options.Rebuild();
        if (!_applying) EditorAsync.Track(ApplyAsync(), "project_settings.apply");
    }

    // One rebuild at a time: what is asked for meanwhile follows in one more.
    private async Task ApplyAsync()
    {
        _applying = true;
        try
        {
            while (_wanted is { } next && !JsonNode.DeepEquals(next, _content))
            {
                // It tells a failure itself, and then the page shows what the Project still has.
                await _options.Registry.RunAsync(SetPluginsCommand, new JsonObject { ["plugins"] = next.DeepClone() }, CommandSource.Button, interactive: true);
                await ReadAsync();
                if (ReferenceEquals(_wanted, next)) break;
            }
        }
        finally
        {
            (_applying, _wanted) = (false, null);
            _options.Rebuild();
        }
    }

    /// <summary>The window, or null while it is closed.</summary>
    public UiNode? Node(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!_open) return null;
        var msg = ctx.Messages;
        return SettingsFrame.Build(ctx, _options.Surface()?.Tree, "project-settings", msg.Get(I18nKeys.ProjectSettingsTitle),
            [new SettingsFrame.Page(PluginsPage, msg.Get(I18nKeys.ProjectSettingsPagePlugins), IconName.Component)],
            PluginsPage, static _ => { }, Cancel, Close, _problem is null ? PluginGroups(ctx) : [EditorControls.EmptyState(ctx, "problem", msg.Get(I18nKeys.ProjectSettingsUnreadable), _problem, detailVerbatim: true)]);
    }

    private static UiNode Text(string key, TypeToken type, string text, UiColor color, bool verbatim = false) => new()
    {
        Key = key,
        Text = new UiText(text, EditorControls.TextStyleOf(type), Verbatim: verbatim, MaxLines: 1),
        Style = new UiStyle { Color = color, MinWidth = 0.0 },
    };

    private static UiNode Column(string key, double gap, IReadOnlyList<UiNode> children, UiStyle? style = null) =>
        new() { Key = key, Style = (style ?? new UiStyle()) with { FlexDirection = FlexDirection.Column, Gap = gap }, Children = children };

    private static UiNode Line(string key, double gap, IReadOnlyList<UiNode> children, UiStyle? style = null) =>
        new() { Key = key, Style = (style ?? new UiStyle()) with { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = gap }, Children = children };

    private List<UiNode> PluginGroups(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var page = new List<UiNode>
        {
            _applying
                ? Text("rebuilding", t.Type.Caption, msg.Get(I18nKeys.ProjectSettingsRebuilding), t.Color.Accent.Text)
                : Text("hint", t.Type.Caption, msg.Get(I18nKeys.ProjectSettingsPluginsHint), t.Color.Text.Tertiary),
        };
        foreach (var (key, title, rows) in new[]
        {
            ("engine", I18nKeys.ProjectSettingsEngine, _rows.Where(static row => !row.OfGame).ToArray()),
            ("game", I18nKeys.ProjectSettingsThisGame, _rows.Where(static row => row.OfGame).ToArray()),
        })
        {
            if (rows.Length == 0) continue;
            page.Add(Column(key, t.Space[4],
                [Text("title", t.Type.Heading, msg.Get(title), t.Color.Text.Primary), .. rows.Select(row => Row(ctx, row))],
                new UiStyle { FlexShrink = 0.0, Padding = new Edges(t.Space[2], 0.0, t.Space[2], 0.0) }));
        }
        return page;
    }

    private static string NameOf(MessageCatalog msg, string id, out bool localized) =>
        (localized = msg.TryGet("plugins", id, out var name)) ? name! : id;

    /// <summary>What the user knows these Plugins by.</summary>
    internal static string NamesOf(MessageCatalog msg, IEnumerable<string> ids) => msg.Formatters.List(ids.Select(id => NameOf(msg, id, out _)));

    private UiNode Row(BuildContext ctx, PluginRow row)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var on = Shown.ContainsKey(row.Id);
        var locked = _options.Code.Refused()?.Invoke(msg);
        var name = NameOf(msg, row.Id, out var localized);
        string[] missing = [.. row.Needs.Where(id => !Shown.ContainsKey(id))];
        string[] needingIt = [.. _rows.Where(other => Shown.ContainsKey(other.Id) && other.Needs.Contains(row.Id)).Select(other => NameOf(msg, other.Id, out _))];
        string[] neededBy = row.GameNeedsIt ? [.. needingIt, msg.Get(I18nKeys.ProjectSettingsGameCode)] : needingIt;
        var needed = neededBy.Length > 0 ? msg.Format(I18nKeys.ProjectSettingsNeededBy, ("names", ctx.Formatters.List(neededBy))) : null;
        // The lines above the refusal name who holds it.
        var held = !on ? null
            : needingIt.Length > 0 ? msg.Get(I18nKeys.ProjectSettingsHeldByPlugins)
            : row.GameNeedsIt ? msg.Get(I18nKeys.ProjectSettingsHeldByCode)
            : row.UsedBy.Count > 0 ? msg.Get(I18nKeys.ProjectSettingsHeldByFiles)
            : null;
        void TurnOn() => Change(content =>
        {
            foreach (var id in missing) content.TryAdd(id, new JsonObject());
            content[row.Id] = new JsonObject();
        });

        var about = new List<UiNode>
        {
            Text("name", t.Type.BodyStrong, name, t.Color.Text.Primary, verbatim: !localized),
        };
        if (msg.TryGet("pluginHints", row.Id, out var hint)) about.Add(Text("does", t.Type.Caption, hint, t.Color.Text.Secondary));
        else if (row.Summary is { } summary) about.Add(Text("does", t.Type.Caption, summary, t.Color.Text.Secondary, verbatim: true));

        var facts = new List<UiNode>();
        if (row.Needs.Count > 0) facts.Add(Text("needs", t.Type.Caption, msg.Format(I18nKeys.ProjectSettingsNeeds, ("names", NamesOf(msg, row.Needs))), t.Color.Text.Tertiary));
        if (needed is not null) facts.Add(Text("needed-by", t.Type.Caption, needed, t.Color.Text.Tertiary));
        if (row.UsedBy.Count > 0) facts.Add(UsedBy(ctx, row));
        if (facts.Count > 0) about.Add(Line("facts", t.Space[4], facts));
        if (_showsFiles.Contains(row.Id))
            about.Add(Column("files", 2.0, [.. row.UsedBy.Select(file => Text(file, t.Type.Caption, file, t.Color.Text.Secondary, verbatim: true))], new UiStyle { Padding = new Edges(0.0, 0.0, 0.0, t.Space[4]) }));

        if (_asking == row.Id && held is not null)
        {
            about.Add(Line("refused", t.Space[1],
            [
                EditorControls.IconNode("icon", IconName.Warning, t.Size.IconSm, new UiStyle { Color = t.Color.Status.Warning }),
                Text("why", t.Type.Body, held, t.Color.Text.Primary),
            ], new UiStyle { Padding = new Edges(t.Space[1], 0.0, 0.0, 0.0) }));
        }
        else if (_asking == row.Id && !on && missing.Length > 0)
        {
            about.Add(Line("asking", t.Space[2],
            [
                Text("also", t.Type.Body, msg.Format(I18nKeys.ProjectSettingsAlsoTurnsOn, ("names", NamesOf(msg, missing))), t.Color.Text.Primary),
                EditorControls.Button(t, new ButtonSpec("turn-on", msg.Get(I18nKeys.ProjectSettingsTurnOn), _ => TurnOn(), ButtonVariant.Primary)),
                EditorControls.Button(t, new ButtonSpec("cancel", msg.Get(I18nKeys.CommonCancel), _ => Cancel())),
            ], new UiStyle { Padding = new Edges(t.Space[1], 0.0, 0.0, 0.0) }));
        }

        if (on && row.OptionsFrom is { } from)
        {
            about.Add(Text("options-from", t.Type.Caption,
                msg.Format(I18nKeys.ProjectSettingsOptionsFrom, ("name", from.Length == 0 ? msg.Get(I18nKeys.ProjectSettingsGameCode) : NameOf(msg, from, out _))), t.Color.Text.Tertiary));
        }
        else if (on && row.Schema is { } schema && InspectorSchema.FieldsOf(schema) is { Length: > 0 } fields)
        {
            about.Add(_fields.Aligned(() => Column("options", 0.0, [.. fields.Select(field => Option(ctx, row, schema, field, locked))],
                new UiStyle { MaxWidth = OptionsWidth, Padding = new Edges(t.Space[1], 0.0, 0.0, 0.0) })));
        }

        return new UiNode
        {
            Key = row.Id,
            Role = UiRole.Group,
            Name = name,
            Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = t.Space[3], FlexShrink = 0.0 },
            Children =
            [
                // As high as the line of the name, to stand beside it.
                Line("turns", 0.0,
                [
                    EditorControls.Switch(t, new ToggleSpec("switch", name, on, _ =>
                    {
                        if (on && held is null) Change(content => content.Remove(row.Id));
                        else if (!on && missing.Length == 0) TurnOn();
                        else
                        {
                            _asking = row.Id;
                            _options.Rebuild();
                        }
                    }, Disabled: locked is not null, Tooltip: new UiTooltip(name, Data: [row.Id], Reason: locked))),
                ], new UiStyle { Height = t.Type.BodyStrong.LineHeight, FlexShrink = 0.0 }),
                Column("about", 2.0, about, new UiStyle { FlexGrow = 1.0, FlexBasis = 0.0, MinWidth = 0.0 }),
            ],
        };
    }

    private UiNode UsedBy(BuildContext ctx, PluginRow row)
    {
        var t = ctx.Tokens;
        var shows = _showsFiles.Contains(row.Id);
        var text = ctx.Messages.Format(I18nKeys.ProjectSettingsUsedBy, ("count", row.UsedBy.Count));
        return new UiNode
        {
            Key = "used-by",
            Role = UiRole.Button,
            Name = text,
            States = new UiStates { Expanded = shows },
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, FlexShrink = 0.0, Radius = t.Radius.Xs, Color = t.Color.Text.Secondary, Cursor = "pointer" },
            Variants = new UiVariants { Hover = new UiPaintStyle { Color = t.Color.Text.Primary }, FocusVisible = EditorControls.FocusRing(t) },
            OnClick = _ =>
            {
                if (!_showsFiles.Remove(row.Id)) _showsFiles.Add(row.Id);
                _options.Rebuild();
            },
            Children =
            [
                EditorControls.IconNode("chevron", shows ? IconName.ChevronDown : IconName.ChevronRight, t.Size.IconXs),
                new UiNode { Key = "label", Text = new UiText(text, EditorControls.TextStyleOf(t.Type.Caption)) },
            ],
        };
    }

    // One field of a Plugin's options. The file holds an option only while it is not the usual one, which the schema names.
    private UiNode Option(BuildContext ctx, PluginRow row, JsonObject schema, SchemaField field, string? disabled)
    {
        var label = InspectorSchema.FieldLabel(row.Id, field, ctx.Messages, out var localized);
        var tooltip = new UiTooltip(label, Description: field.Description, Data: [field.Key]);
        var usual = schema["properties"]![field.Key]!["default"];
        var value = Shown[row.Id]![field.Key] ?? usual;
        var option = $"{row.Id}/{field.Key}";
        var shown = _dragged is { } dragged && dragged.Option == option ? dragged.Value : value;

        void Set(JsonNode? next) => Change(content =>
        {
            if (content[row.Id] is not JsonObject table) return;
            table.Remove(field.Key);
            if (next is not null && !JsonNode.DeepEquals(next, usual)) table[field.Key] = next;
        });

        // A drag rebuilds the Game once, when it ends.
        Action<FieldEdit<T>> Edit<T>(T from, Func<T, JsonNode?> write) => edit =>
        {
            _dragged = edit.Phase == FieldPhase.Drag ? (option, write(edit.Apply(from))) : null;
            if (edit.Phase is FieldPhase.Drag or FieldPhase.Cancel) _options.Rebuild();
            else Set(write(edit.Apply(from)));
        };

        static string Written(JsonNode? node) => JsonNodeHelpers.TryGetString(node, out var text) ? text : node is null ? "" : JsonUtil.ToCompactJson(node);
        static JsonNode? Read(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return JsonNode.Parse(text); }
            catch (JsonException) { return JsonValue.Create(text.Trim()); }
        }

        switch (field.Shape)
        {
            case NumberFieldShape number when JsonNodeHelpers.TryGetDouble(usual, out var standard) && JsonNodeHelpers.TryGetDouble(value, out var from) && JsonNodeHelpers.TryGetDouble(shown, out var now):
                return _fields.Number(ctx, new NumberFieldSpec(field.Key, label, now,
                    Edit(from, to => number.Spec.Integer ? JsonValue.Create((long)Math.Round(to)) : JsonValue.Create(to)), number.Spec, standard, disabled, tooltip, !localized));
            case BoolFieldShape { Number: false } when JsonNodeHelpers.TryGetBool(usual, out var standard) && JsonNodeHelpers.TryGetBool(value, out var from):
                return _fields.Checkbox(ctx, new FieldSpec<bool>(field.Key, label, from, Edit(from, static to => JsonValue.Create(to)), true, standard, disabled, tooltip, !localized));
            case EnumFieldShape choice when JsonNodeHelpers.TryGetString(usual, out var standard) && JsonNodeHelpers.TryGetString(value, out var from):
                return _fields.Dropdown(ctx, new DropdownFieldSpec(field.Key, label, from, [.. choice.Options.Select(static o => new DropdownOption(o, o))],
                    Edit(from, static to => JsonValue.Create(to)), standard, disabled, tooltip, !localized));
            default:
                var asText = field.Shape is StringFieldShape;
                return _fields.Text(ctx, new TextFieldSpec(field.Key, label, Written(value),
                    Edit(Written(value), to => asText && to.Length > 0 ? JsonValue.Create(to) : Read(to)),
                    Placeholder: ctx.Messages.Get(I18nKeys.ProjectSettingsNotSet), DefaultValue: usual is null ? null : Written(usual), Disabled: disabled, LabelTooltip: tooltip, LabelVerbatim: !localized));
        }
    }
}
