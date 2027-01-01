using System.Collections.Immutable;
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
    Func<PlaySession> Play,
    Func<UiText, double?>? Measure = null);

/// <summary>
/// The settings of the open Project. Its first page turns the Optional Plugins of the engine and of the Game on and off, and each
/// Plugin that is on and has options has a page for them. A change goes into <c>project.icicle</c> and rebuilds the Game, or does
/// neither when that fails.
/// </summary>
public sealed class ProjectSettingsModal
{
    private const string PluginsPage = "plugins";
    /// <summary>The page that says how the picture is drawn.</summary>
    internal const string RenderPage = "icicle.render";
    private const string SetPluginsCommand = "project.set-plugins";
    private const int FilesShown = 5;

    private enum PluginGroup { Always, Engine, Game }

    /// <summary>What the Host tells of one Plugin.</summary>
    /// <param name="OptionsFrom">The Plugin whose code sets its options, empty for the Game's own; null when the Project does.</param>
    private sealed record PluginRow(
        string Id, PluginGroup Group, string? Summary, IconName Icon, JsonObject? Schema, ImmutableArray<SchemaField> Fields, IReadOnlyList<string> Needs, bool GameNeedsIt, IReadOnlyList<string> UsedBy, string? OptionsFrom);

    private readonly ProjectSettingsOptions _options;
    private readonly EditorFields _fields;
    private bool _open;
    private string _page = PluginsPage;
    private IReadOnlyList<PluginRow> _rows = [];
    private JsonObject _content = [];
    private string? _problem;
    // What the user asked for and the Project does not have yet.
    private JsonObject? _wanted;
    private bool _applying;
    // The Plugin whose switch was pressed in vain: it waits for a yes to what else it turns on, or says what keeps it on.
    private string? _asking;
    private bool _reveal;
    private (string Option, JsonNode? Value)? _dragged;

    public ProjectSettingsModal(ProjectSettingsOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _fields = new EditorFields(new FieldsOptions(
            Rebuild: options.Rebuild,
            Surface: options.Surface,
            Measure: options.Measure,
            Cards: true));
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

    /// <summary>Scrolls to a note that has opened below the edge of the window, once it has its place.</summary>
    public void Frame()
    {
        if (!_reveal) return;
        var tree = _options.Surface()?.Tree;
        var note = _asking is null ? null : tree?.FindKey(NoteOf(_asking));
        _reveal = note is null && _asking is not null;
        if (note is not null) tree!.ScrollIntoView(note.Id);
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
            Run: async (_, args) =>
            {
                // The window opens with its pages: the focus goes to the open one, and a page opens when it gets the focus.
                await ReadAsync(JsonNodeHelpers.TryGetString(args?["page"], out var page) ? page : PluginsPage);
                _open = true;
                _options.Rebuild();
                return null;
            })
        {
            Icon = IconName.Settings,
            ParamsSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["page"] = new JsonObject { ["type"] = "string", ["description"] = "The Plugin whose options to show; the list of Plugins without it." } },
                ["additionalProperties"] = false,
            },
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

    /// <param name="page">The page to turn to; null stays on the one that is open.</param>
    private async Task ReadAsync(string? page = null)
    {
        try
        {
            var read = await PluginsAsync();
            var game = read["game"]!.GetValue<string>();
            _rows = [.. read["plugins"]!.AsArray().Select(row => new PluginRow(
                row!["id"]!.GetValue<string>(),
                row["group"]!.GetValue<string>() switch { "always" => PluginGroup.Always, "engine" => PluginGroup.Engine, _ => PluginGroup.Game },
                row["summary"]?.GetValue<string>(),
                row["icon"]?.GetValue<string>() is { } name && IconCatalog.TryParse(name, out var icon) ? icon : IconName.Component,
                row["schema"] as JsonObject,
                row["schema"] is JsonObject schema ? InspectorSchema.FieldsOf(schema) : [],
                JsonNodeHelpers.Strings(row["needs"]),
                JsonNodeHelpers.Strings(row["neededBy"]).Contains(game),
                JsonNodeHelpers.Strings(row["usedBy"]),
                row["configuredBy"]?.GetValue<string>() is { } by ? by == game ? "" : by : null))];
            _content = (JsonObject)read["content"]!.DeepClone();
            _problem = null;
        }
        catch (Exception ex)
        {
            (_rows, _problem) = ([], ex.Message);
        }
        _page = page ?? _page;
        KeepPage();
        _options.Rebuild();
    }

    private bool IsOn(PluginRow row) => row.Group == PluginGroup.Always || Shown.ContainsKey(row.Id);

    // Options in a table of their own have no field yet.
    private bool HasPage(PluginRow row) => IsOn(row) && row.Fields.Any(static field => field.Shape is not GroupFieldShape);

    // The page of a Plugin goes with it.
    private void KeepPage()
    {
        if (!_rows.Any(row => row.Id == _page && HasPage(row))) _page = PluginsPage;
    }

    // What is shown: what the user asked for, also while the Game is still being rebuilt with it.
    private JsonObject Shown => _wanted ?? _content;

    private void Change(Action<JsonObject> change)
    {
        var next = (JsonObject)Shown.DeepClone();
        change(next);
        (_wanted, _asking) = (next, null);
        KeepPage();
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
            KeepPage();
            _options.Rebuild();
        }
    }

    /// <summary>The window, or null while it is closed.</summary>
    public UiNode? Node(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!_open) return null;
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        PluginRow[] withPage = [.. _rows.Where(HasPage)];
        SettingsFrame.Page PageOf(PluginRow row)
        {
            var name = NameOf(msg, row.Id, out var localized);
            return new(row.Id, name, row.Icon, HintOf(msg, row),
                msg.Get(row.Group == PluginGroup.Always ? I18nKeys.ProjectSettingsGroupGame : I18nKeys.ProjectSettingsGroupPlugins), Verbatim: !localized);
        }

        void Select(string page)
        {
            (_page, _asking) = (page, null);
            _options.Rebuild();
        }

        var status = !_applying ? null : Line("status", t.Space[1],
        [
            EditorControls.IconNode("icon", IconName.Busy, t.Size.IconSm, new UiStyle { Color = t.Color.Accent.Text }),
            Text("text", t.Type.Caption, msg.Get(I18nKeys.ProjectSettingsRebuilding), t.Color.Accent.Text),
        ], new UiStyle { FlexShrink = 0.0 });
        return SettingsFrame.Build(ctx, _options.Surface()?.Tree, "project-settings", msg.Get(I18nKeys.ProjectSettingsTitle),
            [
                new SettingsFrame.Page(PluginsPage, msg.Get(I18nKeys.ProjectSettingsPagePlugins), IconName.Connected, msg.Get(I18nKeys.ProjectSettingsPluginsHint)),
                .. withPage.Where(static row => row.Group == PluginGroup.Always).Select(PageOf),
                .. withPage.Where(static row => row.Group != PluginGroup.Always).Select(PageOf),
            ],
            _page, Select, Cancel, Close,
            _problem is not null ? [EditorControls.EmptyState(ctx, "problem", msg.Get(I18nKeys.ProjectSettingsUnreadable), _problem, detailVerbatim: true)]
                : _page == PluginsPage ? [PluginList(ctx)]
                : [Options(ctx, withPage.First(row => row.Id == _page))],
            status);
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

    private UiNode PluginList(BuildContext ctx)
    {
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        var groups = new List<UiNode>();
        foreach (var (key, title, group) in new[] { ("engine", I18nKeys.ProjectSettingsEngine, PluginGroup.Engine), ("game", I18nKeys.ProjectSettingsThisGame, PluginGroup.Game) })
        {
            PluginRow[] rows = [.. _rows.Where(row => row.Group == group)];
            if (rows.Length == 0) continue;
            groups.Add(SettingsFrame.Section(t, key, msg.Get(title), [.. rows.Select(row => Row(ctx, row))]));
        }
        // A press beside the rows closes the open note.
        return Column("list", t.Space[4], groups, new UiStyle { FlexShrink = 0.0 }) with
        {
            Focusable = false,
            OnClick = _asking is null ? null : _ => Cancel(),
        };
    }

    private static string NameOf(MessageCatalog msg, string id, out bool localized) =>
        (localized = msg.TryGet("plugins", id, out var name)) ? name! : id;

    private static string NoteOf(string plugin) => $"note-{plugin}";

    private static string? HintOf(MessageCatalog msg, PluginRow row) => msg.TryGet("pluginHints", row.Id, out var hint) ? hint : row.Summary;

    /// <summary>What the user knows these Plugins by.</summary>
    internal static string NamesOf(MessageCatalog msg, IEnumerable<string> ids) => msg.Formatters.List(ids.Select(id => NameOf(msg, id, out _)));

    // The whole row is the switch.
    private UiNode Row(BuildContext ctx, PluginRow row)
    {
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        var on = IsOn(row);
        var locked = _options.Code.Refused()?.Invoke(msg);
        var name = NameOf(msg, row.Id, out var localized);
        string[] missing = [.. row.Needs.Where(id => !Shown.ContainsKey(id))];
        var held = on ? HeldBy(ctx, row) : [];
        void TurnOn() => Change(content =>
        {
            foreach (var id in missing) content.TryAdd(id, new JsonObject());
            content[row.Id] = new JsonObject();
        });

        void Press()
        {
            if (_asking != row.Id && on && held.Count == 0) Change(content => content.Remove(row.Id));
            else if (_asking != row.Id && !on && missing.Length == 0) TurnOn();
            else
            {
                _asking = _asking == row.Id ? null : row.Id;
                _reveal = _asking is not null;
                _options.Rebuild();
            }
        }

        var track = EditorControls.Switch(t, new ToggleSpec("track", name, on, static _ => { }, Disabled: locked is not null));
        var line = EditorControls.CardRow(t,
            new CardRowSpec("switch", name, HintOf(msg, row), row.Icon, on ? t.Color.Text.Primary : t.Color.Text.Tertiary,
                Strong: true, TitleVerbatim: !localized, HintVerbatim: !localized),
            track with { Role = null, Name = null, States = null, Variants = null, OnClick = null });
        var children = new List<UiNode>
        {
            line with
            {
                Role = UiRole.Switch,
                Name = name,
                States = track.States,
                Tooltip = new UiTooltip(name, row.Needs.Count == 0 ? null : msg.Format(I18nKeys.ProjectSettingsNeeds, ("names", NamesOf(msg, row.Needs))), Data: [row.Id], Reason: locked),
                Style = line.Style! with { Cursor = locked is null ? "pointer" : null },
                Variants = locked is not null ? new UiVariants() : new UiVariants
                {
                    Hover = new UiPaintStyle { Background = t.Color.State.Hover },
                    Press = new UiPaintStyle { Background = t.Color.State.Press },
                    // Inside, as the card cuts off what is around it.
                    FocusVisible = EditorControls.FocusRing(t, -t.Stroke.Focus),
                },
                OnClick = locked is null ? _ => Press() : null,
            },
        };
        if (_asking == row.Id)
        {
            if (held.Count > 0) children.Add(Note(t, row.Id, IconName.Warning, t.Color.Status.Warning, held));
            else if (!on && missing.Length > 0)
            {
                children.Add(Note(t, row.Id, IconName.Info, t.Color.Status.Info,
                    [Text("also", t.Type.Body, msg.Format(I18nKeys.ProjectSettingsAlsoTurnsOn, ("names", NamesOf(msg, missing))), t.Color.Text.Primary)],
                    EditorControls.Button(t, new ButtonSpec("turn-on", msg.Get(I18nKeys.ProjectSettingsTurnOn), _ => TurnOn(), ButtonVariant.Primary)),
                    EditorControls.Button(t, new ButtonSpec("cancel", msg.Get(I18nKeys.CommonCancel), _ => Cancel()))));
            }
        }
        return Column(row.Id, 0.0, children, new UiStyle { FlexShrink = 0.0 });
    }

    // What keeps a Plugin on, and what to do about it.
    private List<UiNode> HeldBy(BuildContext ctx, PluginRow row)
    {
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        var lines = new List<UiNode>();
        void Say(string key, string text) => lines.Add(Text(key, t.Type.Body, text, t.Color.Text.Primary));

        string[] needing = [.. _rows.Where(other => Shown.ContainsKey(other.Id) && other.Needs.Contains(row.Id)).Select(static other => other.Id)];
        if (needing.Length > 0) Say("plugins", msg.Format(I18nKeys.ProjectSettingsHeldByPlugins, ("names", NamesOf(msg, needing))));
        if (row.GameNeedsIt) Say("code", msg.Get(I18nKeys.ProjectSettingsHeldByCode));
        if (row.UsedBy.Count > 0)
        {
            Say("files", msg.Get(I18nKeys.ProjectSettingsHeldByFiles));
            lines.AddRange(row.UsedBy.Take(FilesShown).Select(file => Text(file, t.Type.Caption, file, t.Color.Text.Secondary, verbatim: true)));
            if (row.UsedBy.Count > FilesShown)
                lines.Add(Text("more", t.Type.Caption, msg.Format(I18nKeys.ProjectSettingsMore, ("count", row.UsedBy.Count - FilesShown)), t.Color.Text.Tertiary));
        }
        return lines;
    }

    // Under its row, as wide as that.
    private static UiNode Note(DesignTokens t, string plugin, IconName icon, UiColor color, IReadOnlyList<UiNode> lines, params IReadOnlyList<UiNode> buttons) => new()
    {
        Key = NoteOf(plugin),
        Style = new UiStyle { FlexDirection = FlexDirection.Column, FlexShrink = 0.0, Padding = new Edges(t.Space[1], t.Space[4], t.Space[3], t.Space[4]) },
        Children =
        [
            Line("box", t.Space[2],
            [
                new UiNode
                {
                    Key = "mark",
                    // Beside the first line.
                    Style = new UiStyle { AlignSelf = AlignSelf.Start, Height = buttons.Count > 0 ? t.Size.Control : t.Type.Body.LineHeight, AlignItems = AlignItems.Center, FlexShrink = 0.0 },
                    Children = [EditorControls.IconNode("icon", icon, t.Size.Icon, new UiStyle { Color = color })],
                },
                Column("lines", 2.0, lines, new UiStyle { FlexGrow = 1.0, FlexBasis = 0.0, MinWidth = 0.0 }),
                .. buttons,
            ], new UiStyle { Padding = Edges.Symmetric(t.Space[2], t.Space[3]), Radius = t.Radius.Sm, Background = t.Color.Surface.Input }),
        ],
    };

    private UiNode Options(BuildContext ctx, PluginRow row)
    {
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        if (row.OptionsFrom is { } from)
        {
            return Text("options-from", t.Type.Body,
                msg.Format(I18nKeys.ProjectSettingsOptionsFrom, ("name", from.Length == 0 ? msg.Get(I18nKeys.ProjectSettingsGameCode) : NameOf(msg, from, out _))), t.Color.Text.Primary);
        }
        var locked = _options.Code.Refused()?.Invoke(msg);
        if (row.Id == RenderPage) return Rendering(ctx, row, locked);
        UiNode[] options = [.. row.Fields.Select(field => Option(ctx, row, field, locked))];
        if (row.Id != PlaySession.NetPlugin) return SettingsFrame.Section(t, "options", title: null, options);
        var network = _options.Play().Network;
        return Column("options-and-network", t.Space[4],
        [
            SettingsFrame.Section(t, "options", msg.Get(I18nKeys.ProjectSettingsInTheGame), options),
            SettingsFrame.Section(t, "network", msg.Get(I18nKeys.ProjectSettingsInTheEditor),
                NetworkField(ctx, "delay", network.Delay, 1000, msg.Get(I18nKeys.ProjectSettingsNetworkDelay), msg.Get(I18nKeys.ProjectSettingsNetworkDelayHint)),
                NetworkField(ctx, "jitter", network.Jitter, 1000, msg.Get(I18nKeys.ProjectSettingsNetworkJitter), msg.Get(I18nKeys.ProjectSettingsNetworkJitterHint)),
                NetworkField(ctx, "loss", network.Loss, 50, msg.Get(I18nKeys.ProjectSettingsNetworkLoss), msg.Get(I18nKeys.ProjectSettingsNetworkLossHint))),
        ], new UiStyle { FlexShrink = 0.0 });
    }

    // How the picture is scaled up comes first; its size only counts where no window gives one.
    private UiNode Rendering(BuildContext ctx, PluginRow row, string? locked)
    {
        var (t, msg) = (ctx.Tokens, ctx.Messages);
        var off = !JsonNodeHelpers.TryGetString(Shown[row.Id]?["upscaler"], out var upscaler) || upscaler == "none";
        UiNode[] Rows(Func<string, bool> which) =>
            [.. row.Fields.Where(field => which(field.Key)).Select(field => Option(ctx, row, field, locked ?? (off && field.Key is "quality" or "sharpness" ? msg.Get(I18nKeys.ProjectSettingsNeedsUpscaler) : null)))];
        static bool IsSize(string key) => key is "width" or "height";
        return Column("rendering", t.Space[4],
        [
            SettingsFrame.Section(t, "upscaling", msg.Get(I18nKeys.ProjectSettingsUpscaling), Rows(static key => !IsSize(key))),
            SettingsFrame.Section(t, "size", msg.Get(I18nKeys.ProjectSettingsWithoutWindow), Rows(IsSize)),
        ], new UiStyle { FlexShrink = 0.0 });
    }

    /// <summary>One number of the network between the players in the Editor, which is no part of the Project.</summary>
    private UiNode NetworkField(BuildContext ctx, string key, double value, double most, string label, string hint) => _fields.Number(ctx, new NumberFieldSpec(
        $"network-{key}", label, _dragged is { } dragged && dragged.Option == key && JsonNodeHelpers.TryGetDouble(dragged.Value, out var now) ? now : value,
        edit =>
        {
            var next = Math.Round(Math.Clamp(edit.Apply(value), 0.0, most));
            _dragged = edit.Phase == FieldPhase.Drag ? (key, JsonValue.Create(next)) : null;
            if (edit.Phase is FieldPhase.Drag or FieldPhase.Cancel) _options.Rebuild();
            else _options.Play().SetNetwork(key, next);
        },
        new NumberSpec(Integer: true, Unit: key == "loss" ? "%" : "ms", Min: 0.0, Max: most), DefaultValue: 0.0, LabelTooltip: new UiTooltip(label, Description: hint)));

    // One field of a Plugin's options. The file holds an option only while it is not the usual one, which the schema names.
    private UiNode Option(BuildContext ctx, PluginRow row, SchemaField field, string? disabled)
    {
        var label = InspectorSchema.FieldLabel(row.Id, field, ctx.Messages, out var localized);
        var tooltip = new UiTooltip(label, Description: ctx.Messages.TryGet("optionHints", $"{row.Id}.{field.Key}", out var hint) ? hint : field.Description, Data: [field.Key]);
        var usual = row.Schema!["properties"]![field.Key]!["default"];
        var value = Shown[row.Id]?[field.Key] ?? usual;
        var option = $"{row.Id}.{field.Key}";
        var shape = field.Shape;
        var standard = shape.Shown(usual);
        var from = shape.Shown(value);
        var now = _dragged is { } dragged && dragged.Option == option ? shape.Shown(dragged.Value) : from;

        void Set(JsonNode? next) => Change(content =>
        {
            if (content[row.Id] is not JsonObject table)
            {
                if (row.Group != PluginGroup.Always) return;
                content[row.Id] = table = [];
            }
            table.Remove(field.Key);
            if (next is not null && !JsonNode.DeepEquals(next, usual)) table[field.Key] = next;
            // Its table turns it on, unless it is always on: then an empty one says nothing.
            if (row.Group == PluginGroup.Always && table.Count == 0) content.Remove(row.Id);
        });

        // A drag rebuilds the Game once, when it ends.
        Action<FieldEdit<T>> Edit<T>(T before, Func<T, JsonNode?> write) => edit =>
        {
            _dragged = edit.Phase == FieldPhase.Drag ? (option, write(edit.Apply(before))) : null;
            if (edit.Phase is FieldPhase.Drag or FieldPhase.Cancel) _options.Rebuild();
            else Set(write(edit.Apply(before)));
        };

        // Words that say no value of it go to the Game as they are, and that says what it takes.
        JsonNode? Typed(string text)
        {
            if (text.Length == 0) return null;
            try { return shape.Kept(shape.Parse(text)); }
            catch (FormatException) { return JsonValue.Create(text); }
        }

        switch (shape)
        {
            case NumberFieldShape number when JsonNodeHelpers.TryGetDouble(standard, out var usually) && JsonNodeHelpers.TryGetDouble(from, out var before) && JsonNodeHelpers.TryGetDouble(now, out var held):
                return _fields.Number(ctx, new NumberFieldSpec(option, label, held, Edit(before, to => shape.Kept(JsonValue.Create(to))), number.Spec, usually, disabled, tooltip, !localized));
            case BoolFieldShape when JsonNodeHelpers.TryGetBool(standard, out var usually) && JsonNodeHelpers.TryGetBool(from, out var before):
                return _fields.Toggle(ctx, new FieldSpec<bool>(option, label, before, Edit(before, to => shape.Kept(JsonValue.Create(to))), true, usually, disabled, tooltip, !localized));
            case EnumFieldShape choice when JsonNodeHelpers.TryGetString(standard, out var usually) && JsonNodeHelpers.TryGetString(from, out var before):
                return _fields.Dropdown(ctx, new DropdownFieldSpec(option, label, before, InspectorSchema.ValueOptions(row.Id, choice.Options, ctx.Messages),
                    Edit(before, static to => JsonValue.Create(to)), usually, disabled, tooltip, !localized));
            case FlagsFieldShape flags when JsonNodeHelpers.TryGetInt64(standard, out var usually) && JsonNodeHelpers.TryGetInt64(from, out var before):
                return _fields.Flags(ctx, new FlagsFieldSpec(option, label, [before], InspectorSchema.FlagOptions(row.Id, flags, ctx.Messages),
                    Edit(before, static to => JsonValue.Create(to)), usually, disabled, tooltip, !localized));
            default:
                // Without a value it is empty, and not what the shape shows of none.
                var text = value is null ? string.Empty : shape.Text(from);
                return _fields.Text(ctx, new TextFieldSpec(option, label, text, Edit(text, Typed),
                    Placeholder: ctx.Messages.Get(I18nKeys.ProjectSettingsNotSet), DefaultValue: usual is null ? null : shape.Text(standard), Disabled: disabled, LabelTooltip: tooltip, LabelVerbatim: !localized));
        }
    }
}
