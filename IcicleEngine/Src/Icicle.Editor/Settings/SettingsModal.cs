using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Protocol;
using Icicle.Editor.Themes;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using EditorKeyBinding = Icicle.Editor.Commands.KeyBinding;

namespace Icicle.Editor.Settings;

/// <summary>Snapshot of viewport configuration displayed on the Settings viewport page.</summary>
public sealed record ViewportSettingsSnapshot(
    IReadOnlyList<EditorViewportState> Viewports,
    int FocusedCell,
    EditorSnapState Snap,
    EditorShowState Show);

/// <summary>External capabilities consumed by <see cref="SettingsModal"/>; every mutation runs an Editor command.</summary>
public interface ISettingsHost
{
    EditorCommandRegistry Registry { get; }
    IMenuController Menus { get; }
    AppearanceController Appearance { get; }
    UiSurface? Surface();
    ImmutableArray<string> KeysOf(EditorCommand command);
    bool Rebound(string id);
    ViewportSettingsSnapshot Viewport();
    bool FocusGameView();
    IStatusFeedSnapshot Feed { get; }
    string? UpscalingError();
    void Rebuild();
}

/// <summary>
/// Four-page Editor Settings modal (<c>appearance</c>, <c>keymap</c>, <c>viewport</c>, <c>upscaling</c>)
/// featuring live theme preview cards, interactive shortcut recording with conflict resolution,
/// viewport defaults, and upscaling status/controls.
/// </summary>
public sealed class SettingsModal
{
    public const double DefaultCameraSpeed = 4.0;
    private const double ModalWidth = 800.0;
    private const double ModalHeight = 600.0;
    private const double ModalMargin = 16.0;
    private const double NavWidth = 200.0;
    private const double LabelWidth = 200.0;
    private const double CardWidth = 168.0;
    private const double CardPreviewHeight = 76.0;

    /// <summary>Settings page ids in display order.</summary>
    public static readonly ImmutableArray<string> SettingsPages =
        ["appearance", "keymap", "viewport", "upscaling"];

    /// <summary>Upscaler backend ids requested via <c>viewport.upscaling</c>.</summary>
    public static readonly ImmutableArray<string> UpscalerChoices =
        ["auto", "tsr", "wgsl-fsr", "wgsl-fsr1", "fsr3", "fsr4", "dlss", "xess", "directsr", "metalfx"];

    /// <summary>Upscaler quality preset ids.</summary>
    public static readonly ImmutableArray<string> UpscaleQualities =
        ["nativeAA", "ultraQuality", "quality", "balanced", "performance", "ultraPerformance"];

    public static readonly ImmutableArray<double> SnapSteps =
        [0.01, 0.1, 0.25, 0.5, 1.0, 2.0, 5.0, 10.0];

    public static readonly ImmutableArray<double> AngleSteps =
        [1.0, 5.0, 10.0, 15.0, 30.0, 45.0, 90.0];

    public static readonly ImmutableArray<(string Mode, string MessageKey)> ViewModes =
    [
        ("lit", "modeLit"),
        ("unlit", "modeUnlit"),
        ("lighting", "modeLighting"),
        ("wireframe", "modeWireframe"),
        ("litWireframe", "modeLitWireframe"),
        ("normals", "modeNormals"),
        ("depth", "modeDepth"),
        ("instances", "modeInstances"),
        ("clusters", "modeClusters"),
        ("lod", "modeLod"),
        ("triangles", "modeTriangles"),
        ("giIrradiance", "modeGiIrradiance"),
        ("giProbes", "modeGiProbes"),
        ("globalSdf", "modeGlobalSdf"),
        ("lightmap", "modeLightmap"),
        ("lightmapDensity", "modeLightmapDensity"),
        ("motionVectors", "modeMotionVectors"),
        ("reactiveMask", "modeReactiveMask"),
    ];

    private static readonly FrozenDictionary<string, string> QualityMessageKeys =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["nativeAA"] = "qualityNativeAa",
            ["ultraQuality"] = "qualityUltraQuality",
            ["quality"] = "qualityQuality",
            ["balanced"] = "qualityBalanced",
            ["performance"] = "qualityPerformance",
            ["ultraPerformance"] = "qualityUltraPerformance",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly ConditionalWeakTable<ThemeDefinition, DesignTokens> PreviewTokensCache = [];

    private sealed record PendingConflict(string CommandId, string Chord, ImmutableArray<string> Others);

    private readonly ISettingsHost _host;
    private readonly EditorFields _fields;

    private bool _open;
    private string _page = "appearance";
    private string _query = string.Empty;
    private bool _focusSearch;
    private string? _recording;
    private bool _byKeys;
    private string? _pressedKeys;
    private PendingConflict? _pending;

    public SettingsModal(ISettingsHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _fields = new EditorFields(new FieldsOptions(
            Rebuild: () => _host.Rebuild(),
            Surface: () => _host.Surface(),
            LabelWidth: LabelWidth,
            Reverted: field => _host.Registry.CreateContext(CommandSource.Button, interactive: true)
                .Status(m => m.Format(I18nKeys.InspectorReverted, ("field", field)))));
    }

    public bool IsOpen => _open;
    public string ActivePage => _page;
    public string? RecordingCommandId => _recording;
    public string? PendingConflictChord => _pending?.Chord;
    public string KeymapQuery => _query;
    public bool SearchByShortcut => _byKeys;

    /// <summary>Opens Settings on <paramref name="page"/> (default <c>appearance</c>), or switches page when already open.</summary>
    public void Open(string? page = null)
    {
        var next = page is not null && SettingsPages.Contains(page, StringComparer.Ordinal) ? page : "appearance";
        _open = true;
        _page = next;
        _focusSearch = string.Equals(next, "keymap", StringComparison.Ordinal);
        _recording = null;
        _pending = null;
        _host.Rebuild();
    }

    /// <summary>Closes Settings immediately if open.</summary>
    public void Close()
    {
        if (!_open) return;
        _open = false;
        _focusSearch = false;
        _recording = null;
        _pending = null;
        _host.Rebuild();
    }

    /// <summary>Handles Escape priority: stop recording -> drop conflict -> clear/exit search -> close modal.</summary>
    public void Cancel()
    {
        var searching = _byKeys || (string.Equals(_page, "keymap", StringComparison.Ordinal) && _query.Length > 0);
        if (_recording is null && _pending is null && !searching)
        {
            Close();
            return;
        }
        if (_recording is null && _pending is null)
        {
            if (!_byKeys) _query = string.Empty;
            _byKeys = false;
            _pressedKeys = null;
            _focusSearch = true;
        }
        _recording = null;
        _pending = null;
        _host.Rebuild();
    }

    /// <summary>Returns the rendered Settings modal overlay node, or <see langword="null"/> while closed.</summary>
    public UiNode? Node(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return _open ? Build(ctx) : null;
    }

    /// <summary>Registers <c>settings.open</c>, <c>settings.close</c>, and <c>keymap.open</c>.</summary>
    public void Register(EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new EditorCommand(
            Id: "settings.open",
            Title: static m => m.Get(I18nKeys.CommandsSettingsOpen),
            Run: (_, args) =>
            {
                var p = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["page"], out var s) ? s : null;
                Open(p);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Settings,
            ParamsSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["page"] = new JsonObject { ["enum"] = JsonUtil.StringArray(SettingsPages) },
                },
                ["additionalProperties"] = false,
            },
        });

        registry.Register(new EditorCommand(
            Id: "settings.close",
            Title: static m => m.Get(I18nKeys.CommandsSettingsClose),
            Run: (_, _) =>
            {
                Close();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
        });

        registry.Register(new EditorCommand(
            Id: "keymap.open",
            Title: static m => m.Get(I18nKeys.CommandsKeymapOpen),
            Run: (_, _) =>
            {
                Open("keymap");
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Keyboard,
        });
    }

    private void Run(string id, JsonNode? args = null) =>
        EditorAsync.Track(_host.Registry.RunAsync(id, args, CommandSource.Button, interactive: true), $"cmd:{id}");

    private void Select(string next)
    {
        if (string.Equals(next, _page, StringComparison.Ordinal)) return;
        _page = next;
        _focusSearch = false;
        _recording = null;
        _pending = null;
        _host.Rebuild();
    }

    private IEnumerable<EditorKeyBinding> CollectBindings(string? overrideId = null, ImmutableArray<string>? overrideKeys = null)
    {
        foreach (var c in _host.Registry.List())
        {
            if (!c.Palette) continue;
            var keys = overrideId is not null && overrideKeys.HasValue && string.Equals(c.Id, overrideId, StringComparison.Ordinal)
                ? overrideKeys.Value
                : _host.KeysOf(c);
            yield return new EditorKeyBinding(c.Id, keys, c.When);
        }
    }

    private ImmutableArray<string> ConflictsOf(string id, string chord)
    {
        var result = ImmutableArray.CreateBuilder<string>();
        foreach (var c in Keymap.FindConflicts(CollectBindings(id, [chord])))
        {
            if (!string.Equals(c.Chord, chord, StringComparison.Ordinal)) continue;
            if (string.Equals(c.FirstId, id, StringComparison.Ordinal)) result.Add(c.SecondId);
            else if (string.Equals(c.SecondId, id, StringComparison.Ordinal)) result.Add(c.FirstId);
        }
        return result.ToImmutable();
    }

    private void Record(string id, string chord)
    {
        _recording = null;
        var others = ConflictsOf(id, chord);
        if (others.IsEmpty)
            Run("keymap.set", new JsonObject { ["command"] = id, ["keys"] = JsonUtil.StringArray([chord]) });
        else
            _pending = new PendingConflict(id, chord, others);
        _host.Rebuild();
    }

    private void Resolve(bool steal)
    {
        if (_pending is null) return;
        var pending = _pending;
        _pending = null;
        if (steal)
        {
            foreach (var other in pending.Others)
            {
                var command = _host.Registry.Get(other);
                if (command is null) continue;
                var kept = _host.KeysOf(command).Where(k => !string.Equals(k, pending.Chord, StringComparison.Ordinal));
                Run("keymap.set", new JsonObject { ["command"] = other, ["keys"] = JsonUtil.StringArray(kept) });
            }
        }
        Run("keymap.set", new JsonObject { ["command"] = pending.CommandId, ["keys"] = JsonUtil.StringArray([pending.Chord]) });
        _host.Rebuild();
    }

    private UiNode Build(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var tree = _host.Surface()?.Tree;
        var winWidth = tree is not null && tree.Width > 0.0 ? tree.Width : ModalWidth;
        var winHeight = tree is not null && tree.Height > 0.0 ? tree.Height : ModalHeight;
        var ring = EditorControls.FocusRing(t);

        UiText TextOf(TypeToken token, string content, bool verbatim = false) =>
            new(content, EditorControls.TextStyleOf(token), Verbatim: verbatim);

        UiNode Label(string key, TypeToken token, string content, UiColor? color = null, bool verbatim = false) => new()
        {
            Key = key,
            Text = TextOf(token, content, verbatim),
            Style = color.HasValue ? new UiStyle { Color = color.Value } : null,
        };

        UiNode Icon(string key, IconName name, UiColor? color = null) =>
            EditorControls.IconNode(key, name, t.Size.Icon, color.HasValue ? new UiStyle { Color = color.Value } : null);

        UiNode Row(string key, string name, UiNode control, string? hint = null)
        {
            var labelChildren = hint is null
                ? new[] { Label("name", t.Type.Body, name, t.Color.Text.Primary) }
                : new[]
                {
                    Label("name", t.Type.Body, name, t.Color.Text.Primary),
                    Label("hint", t.Type.Caption, hint, t.Color.Text.Tertiary),
                };
            return new UiNode
            {
                Key = key,
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.SpaceBetween,
                    Gap = t.Space[4],
                    MinHeight = t.Space[8] + t.Space[1],
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "label",
                        Style = new UiStyle { FlexDirection = FlexDirection.Column, FlexShrink = 1.0, MinWidth = 0.0 },
                        Children = labelChildren,
                    },
                    control,
                ],
            };
        }

        UiNode SecondaryButton(string key, string name, Action press, string? reason = null)
        {
            var disabled = reason is not null;
            return new UiNode
            {
                Key = key,
                Role = UiRole.Button,
                Name = name,
                States = disabled ? new UiStates { Disabled = true } : null,
                Tooltip = disabled ? new UiTooltip(name, Reason: reason) : null,
                Style = new UiStyle
                {
                    FlexShrink = 0.0,
                    Height = t.Size.Control,
                    Padding = Edges.Symmetric(0.0, t.Component.Button.PadX),
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Radius = t.Radius.Sm,
                    Background = t.Component.Button.Fill,
                    Color = disabled ? t.Color.Text.Disabled : t.Component.Button.Text,
                },
                Variants = disabled
                    ? new UiVariants()
                    : new UiVariants
                    {
                        Hover = new UiPaintStyle { Background = t.Component.Button.Hover },
                        Press = new UiPaintStyle { Background = t.Component.Button.Press },
                        FocusVisible = ring,
                    },
                OnClick = disabled ? null : _ => press(),
                Children = [Label("label", t.Type.Body, name)],
            };
        }

        UiNode Section(string key, string title, IReadOnlyList<UiNode> children)
        {
            var list = new UiNode[children.Count + 1];
            list[0] = Label("title", t.Type.Heading, title, t.Color.Text.Primary);
            for (var i = 0; i < children.Count; i++) list[i + 1] = children[i];
            return new UiNode
            {
                Key = key,
                Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = t.Space[1] },
                Children = list,
            };
        }

        UiNode CommandChoice(string key, string name, IReadOnlyList<MenuCommand> items)
        {
            static string KeyOf(MenuCommand c) => c.Key ?? c.Command;
            var current = items.FirstOrDefault(static c => c.Checked?.Invoke() == true);
            var options = items.Select(c => new DropdownOption(
                Value: KeyOf(c),
                Label: c.Label?.Invoke(msg) ?? _host.Registry.Get(c.Command)?.Title(msg) ?? KeyOf(c))).ToArray();
            return _fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: key,
                Label: name,
                Value: current is not null ? KeyOf(current) : string.Empty,
                Options: options,
                OnEdit: e =>
                {
                    if (e.Phase != FieldPhase.Set) return;
                    var pickedKey = e.Apply(string.Empty);
                    var picked = items.FirstOrDefault(c => string.Equals(KeyOf(c), pickedKey, StringComparison.Ordinal));
                    if (picked is not null && !ReferenceEquals(picked, current))
                        Run(picked.Command, picked.Args);
                }));
        }

        UiNode Choice<T>(
            string key,
            string name,
            IEnumerable<T> values,
            T current,
            Func<MessageCatalog, T, string> text,
            string command,
            Func<T, JsonNode> args)
        {
            var cmp = EqualityComparer<T>.Default;
            var items = values.Select(value =>
            {
                var v = value;
                var id = v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v?.ToString() ?? string.Empty;
                return new MenuCommand(
                    Command: command,
                    Key: id,
                    Args: args(v),
                    Label: m => text(m, v),
                    Checked: () => cmp.Equals(v, current));
            }).ToArray();
            return CommandChoice(key, name, items);
        }

        UiNode Flag(string key, string name, bool on, string command, string arg) =>
            _fields.Toggle(ctx, new FieldSpec<bool>(
                Key: key,
                Label: name,
                Value: on,
                OnEdit: e => Run(command, new JsonObject { [arg] = e.Apply(on) })));

        UiNode Hinted(UiNode field, string hint) => new()
        {
            Key = $"{field.Key}-hinted",
            Style = new UiStyle { FlexDirection = FlexDirection.Column },
            Children =
            [
                field,
                new UiNode
                {
                    Key = "hint",
                    Style = new UiStyle { Padding = new Edges(0.0, t.Size.Pad.Panel, 0.0, t.Size.Pad.Panel + LabelWidth) },
                    Children = [Label("text", t.Type.Caption, hint, t.Color.Text.Tertiary)],
                },
            ],
        };

        UiNode BuildPreview(ThemeEntry entry)
        {
            if (entry.Definition is not { } def)
            {
                return new UiNode
                {
                    Key = "preview",
                    Style = new UiStyle
                    {
                        Height = CardPreviewHeight,
                        AlignItems = AlignItems.Center,
                        JustifyContent = JustifyContent.Center,
                        Background = t.Color.Surface.Control,
                    },
                    Children = [Icon("icon", IconName.Error, t.Color.Status.Danger)],
                };
            }

            if (!PreviewTokensCache.TryGetValue(def, out var pt))
            {
                pt = DesignTokens.Resolve(def, Density.Default, reduceMotion: true);
                PreviewTokensCache.AddOrUpdate(def, pt);
            }
            var c = pt.Color;
            UiNode Bar(string key, DimensionValue width, UiColor color, double height = 4.0) => new()
            {
                Key = key,
                Style = new UiStyle { Width = width, Height = height, Radius = t.Radius.Full, Background = color },
            };
            UiNode Island(string key, UiNode[] children, double grow) => new()
            {
                Key = key,
                Style = new UiStyle
                {
                    FlexGrow = grow,
                    FlexBasis = 0.0,
                    FlexDirection = FlexDirection.Column,
                    Gap = 5.0,
                    Padding = 6.0,
                    Radius = 4.0,
                    Background = c.Surface.Panel,
                },
                Children = children,
            };

            return new UiNode
            {
                Key = "preview",
                Style = new UiStyle
                {
                    Height = CardPreviewHeight,
                    FlexDirection = FlexDirection.Row,
                    Gap = 4.0,
                    Padding = new Edges(14.0, 4.0, 4.0, 4.0),
                    Background = c.Surface.App,
                },
                Children =
                [
                    Island("side", [
                        Bar("a", DimensionValue.Percent(70), c.Text.Secondary),
                        new UiNode
                        {
                            Key = "selected",
                            Style = new UiStyle { Height = 8.0, Radius = 2.0, Padding = Edges.Symmetric(2.0, 3.0), Background = c.Selection.Focused },
                            Children = [Bar("text", DimensionValue.Percent(80), c.Text.Primary)],
                        },
                        Bar("b", DimensionValue.Percent(60), c.Text.Tertiary),
                        Bar("c", DimensionValue.Percent(75), c.Text.Tertiary),
                    ], 2.0),
                    Island("main", [
                        Bar("tab", 18.0, c.Accent.Base, 2.0),
                        Bar("heading", DimensionValue.Percent(55), c.Text.Primary),
                        Bar("line", DimensionValue.Percent(85), c.Text.Secondary),
                        Bar("line2", DimensionValue.Percent(65), c.Text.Tertiary),
                        new UiNode
                        {
                            Key = "actions",
                            Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = 4.0, Margin = new Edges(2.0, 0.0, 0.0, 0.0) },
                            Children =
                            [
                                Bar("primary", 22.0, c.Accent.Solid, 8.0),
                                Bar("control", 18.0, c.Surface.Control, 8.0),
                            ],
                        },
                    ], 3.0),
                ],
            };
        }

        IReadOnlyList<UiNode> BuildAppearance()
        {
            var now = _host.Appearance.Current;
            string FormatDiagnostics(ThemeEntry entry) => string.Join('\n', entry.Diagnostics.Select(d =>
            {
                var text = UserThemeCodec.FormatDiagnostic(d, msg);
                return string.IsNullOrEmpty(d.Path)
                    ? text
                    : msg.Format(I18nKeys.SettingsDiagnosticAt, ("path", d.Path), ("text", text));
            }));

            var cards = _host.Appearance.Themes.Select(entry =>
            {
                var on = string.Equals(now.Theme, entry.Id, StringComparison.Ordinal);
                var broken = entry.Definition is null;
                var statusIcon = entry.Status switch
                {
                    ThemeEntryStatus.Broken => ((IconName Icon, UiColor Color)?)(IconName.Error, t.Color.Status.Danger),
                    ThemeEntryStatus.Warnings => (IconName.Warning, t.Color.Status.Warning),
                    _ => null,
                };
                var labelChildren = new List<UiNode>(4)
                {
                    new()
                    {
                        Key = "name",
                        Style = new UiStyle { FlexGrow = 1.0, FlexShrink = 1.0, MinWidth = 0.0, Overflow = OverflowMode.Clip },
                        Children = [Label("text", t.Type.Body, entry.Name, verbatim: true)],
                    },
                };
                if (entry.Source == ThemeSource.User)
                    labelChildren.Add(Label("custom", t.Type.Caption, msg.Get(I18nKeys.SettingsCustomTheme), t.Color.Text.Tertiary));
                if (statusIcon is { } st)
                    labelChildren.Add(Icon("status", st.Icon, st.Color));
                if (on)
                    labelChildren.Add(Icon("check", IconName.Check, t.Color.Text.Primary));

                return new UiNode
                {
                    Key = entry.Id,
                    Role = UiRole.Radio,
                    Name = entry.Name,
                    States = new UiStates
                    {
                        Checked = on ? UiCheckedState.Checked : UiCheckedState.Unchecked,
                        Selected = on,
                        Disabled = broken ? true : null,
                    },
                    Tooltip = entry.Diagnostics.IsEmpty
                        ? null
                        : new UiTooltip(
                            entry.Name,
                            Description: FormatDiagnostics(entry),
                            Reason: broken ? msg.Get(I18nKeys.CommandsThemeUnusable) : null),
                    Style = new UiStyle
                    {
                        Width = CardWidth,
                        FlexDirection = FlexDirection.Column,
                        Overflow = OverflowMode.Clip,
                        Radius = t.Radius.Md,
                        Border = new UiBorder(t.Stroke.Hairline, on ? t.Color.Border.Strong : t.Color.Border.Subtle),
                    },
                    Variants = new UiVariants
                    {
                        Hover = new UiPaintStyle { Border = new UiBorder(1.0, t.Color.Border.Strong) },
                        FocusVisible = ring,
                    },
                    OnClick = broken ? null : _ => Run("view.theme", new JsonObject { ["theme"] = entry.Id }),
                    Children =
                    [
                        BuildPreview(entry),
                        new UiNode
                        {
                            Key = "label",
                            Style = new UiStyle
                            {
                                FlexDirection = FlexDirection.Row,
                                AlignItems = AlignItems.Center,
                                Gap = t.Space[1],
                                Height = t.Size.FieldRow,
                                Padding = Edges.Symmetric(0.0, t.Space[2]),
                                Color = broken ? t.Color.Text.Disabled : t.Color.Text.Primary,
                                Background = on ? t.Color.State.Press : null,
                            },
                            Children = labelChildren,
                        },
                    ],
                };
            }).ToArray();

            var themeActions = new List<UiNode>(3);
            if (_host.Registry.Get("view.edit-theme") is { } editTheme)
            {
                themeActions.Add(SecondaryButton("edit-theme", editTheme.Title(msg), () =>
                {
                    Close();
                    Run("view.edit-theme", new JsonObject { ["theme"] = now.Theme });
                }));
            }
            if (_host.Registry.Get("view.new-theme") is { } newTheme)
                themeActions.Add(SecondaryButton("new-theme", newTheme.Title(msg), () => Run("view.new-theme")));

            var openFolderReason = _host.Registry.Get("view.open-themes-folder")?.Enabled?.Invoke(
                _host.Registry.CreateContext(CommandSource.Button, interactive: true))?.Invoke(msg);
            themeActions.Add(SecondaryButton(
                "open-themes-folder",
                msg.Get(I18nKeys.SettingsOpenThemesFolder),
                () => Run("view.open-themes-folder"),
                openFolderReason));

            return
            [
                CommandChoice("language", msg.Get(I18nKeys.SettingsLanguage), _host.Appearance.Languages()),
                Section("themes", msg.Get(I18nKeys.SettingsTheme), [
                    new UiNode
                    {
                        Key = "cards",
                        Role = UiRole.RadioGroup,
                        Name = msg.Get(I18nKeys.SettingsTheme),
                        Style = new UiStyle
                        {
                            FlexDirection = FlexDirection.Row,
                            FlexWrap = FlexWrap.Wrap,
                            Gap = t.Space[3],
                            Padding = Edges.Symmetric(t.Space[2], 0.0),
                        },
                        Children = cards,
                    },
                    new UiNode
                    {
                        Key = "theme-actions",
                        Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = t.Space[2] },
                        Children = themeActions,
                    },
                ]),
                Choice(
                    "density",
                    msg.Get(I18nKeys.SettingsDensity),
                    EditorPreferences.Densities,
                    now.Density,
                    static (m, d) => m.Get(d == Density.Default ? I18nKeys.SettingsDensityDefault : I18nKeys.SettingsDensityCompact),
                    "view.density",
                    static d => new JsonObject { ["density"] = d == Density.Default ? "default" : "compact" }),
                Choice(
                    "ui-scale",
                    msg.Get(I18nKeys.SettingsUiScale),
                    EditorPreferences.UiScales,
                    now.UiScale,
                    static (m, ratio) => m.Format(I18nKeys.ShellUiScale, ("ratio", ratio)),
                    "view.ui-scale",
                    static scale => new JsonObject { ["scale"] = scale }),
                Hinted(
                    Flag("reduce-motion", msg.Get(I18nKeys.SettingsReduceMotion), now.ReduceMotion, "view.reduce-motion", "enabled"),
                    msg.Get(I18nKeys.SettingsReduceMotionHint)),
            ];
        }

        IReadOnlyList<UiNode> BuildKeymap()
        {
            var q = _query.Trim().ToLowerInvariant();
            var listed = _host.Registry.List().Where(static c => c.Palette).ToArray();
            var clashes = Keymap.FindConflicts(CollectBindings());
            string TitleOf(string id) => _host.Registry.Get(id)?.Title(msg) ?? id;

            bool Matches(EditorCommand c)
            {
                if (_byKeys)
                    return _pressedKeys is null || _host.KeysOf(c).Contains(_pressedKeys, StringComparer.Ordinal);
                if (q.Length == 0) return true;
                return c.Title(msg).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    c.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    _host.KeysOf(c).Any(k => k.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            var rows = listed.Where(Matches).Select(c =>
            {
                var title = c.Title(msg);
                var keys = _host.KeysOf(c);
                var clash = clashes.Where(x => string.Equals(x.FirstId, c.Id, StringComparison.Ordinal) || string.Equals(x.SecondId, c.Id, StringComparison.Ordinal)).ToArray();
                var isRecording = string.Equals(_recording, c.Id, StringComparison.Ordinal);
                var waiting = _pending is not null && string.Equals(_pending.CommandId, c.Id, StringComparison.Ordinal) ? _pending : null;

                var lineChildren = new List<UiNode>(5)
                {
                    new()
                    {
                        Key = "title",
                        Style = new UiStyle { FlexShrink = 1.0, MinWidth = 0.0, Overflow = OverflowMode.Clip },
                        Children = [Label("text", t.Type.Body, title, t.Color.Text.Primary)],
                    },
                    new()
                    {
                        Key = "id",
                        Style = new UiStyle { FlexGrow = 1.0, FlexShrink = 1.0, MinWidth = 0.0, Overflow = OverflowMode.Clip },
                        Children = [Label("text", t.Type.Caption, c.Id, t.Color.Text.Tertiary, verbatim: true)],
                    },
                };

                if (clash.Length > 0)
                {
                    var desc = string.Join('\n', clash.Select(x => msg.Format(
                        I18nKeys.SettingsUsedBy,
                        ("chord", x.Chord),
                        ("name", TitleOf(string.Equals(x.FirstId, c.Id, StringComparison.Ordinal) ? x.SecondId : x.FirstId)))));
                    lineChildren.Add(Icon("conflict", IconName.Warning, t.Color.Status.Warning) with
                    {
                        Tooltip = new UiTooltip(msg.Get(I18nKeys.SettingsKeymapConflicts), Description: desc),
                    });
                }

                lineChildren.Add(new UiNode
                {
                    Key = "keys",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = t.Space[3], FlexShrink = 0.0 },
                    Children = isRecording
                        ? [Label("prompt", t.Type.Caption, msg.Get(I18nKeys.SettingsPressShortcut), t.Color.Text.Primary)]
                        : keys.Select((k, i) => Label(string.Create(CultureInfo.InvariantCulture, $"k{i}"), t.Type.Caption, k, t.Color.Text.Secondary, verbatim: true)).ToArray(),
                });

                if (_host.Rebound(c.Id))
                {
                    lineChildren.Add(EditorControls.IconButton(t, new IconButtonSpec(
                        Key: "reset",
                        Icon: IconName.Reset,
                        Tooltip: new UiTooltip(msg.Get(I18nKeys.CommonResetToDefault)),
                        Color: t.Color.Text.Tertiary,
                        Size: t.Size.ControlSm,
                        OnClick: _ => Run("keymap.reset", new JsonObject { ["command"] = c.Id }))));
                }

                var rowChildren = new List<UiNode>(2)
                {
                    new()
                    {
                        Key = "line",
                        Style = new UiStyle
                        {
                            FlexDirection = FlexDirection.Row,
                            AlignItems = AlignItems.Center,
                            Gap = t.Space[2],
                            Height = t.Size.FieldRow,
                        },
                        Children = lineChildren,
                    },
                };

                if (waiting is not null)
                {
                    rowChildren.Add(new UiNode
                    {
                        Key = "conflict",
                        Style = new UiStyle
                        {
                            FlexDirection = FlexDirection.Row,
                            AlignItems = AlignItems.Center,
                            FlexWrap = FlexWrap.Wrap,
                            Gap = t.Space[2],
                            Padding = new Edges(0.0, 0.0, t.Space[2], 0.0),
                        },
                        Children =
                        [
                            new UiNode
                            {
                                Key = "why",
                                Style = new UiStyle { FlexGrow = 1.0, FlexShrink = 1.0, MinWidth = 0.0 },
                                Children =
                                [
                                    Label(
                                        "text",
                                        t.Type.Caption,
                                        msg.Format(I18nKeys.SettingsUsedBy, ("chord", waiting.Chord), ("name", TitleOf(waiting.Others[0]))),
                                        t.Color.Status.Warning),
                                ],
                            },
                            SecondaryButton("bind-anyway", msg.Get(I18nKeys.CommonBindAnyway), () => Resolve(steal: false)),
                            SecondaryButton("bind-and-remove", msg.Get(I18nKeys.CommonBindAndRemove), () => Resolve(steal: true)),
                            SecondaryButton("cancel", msg.Get(I18nKeys.CommonCancel), Cancel),
                        ],
                    });
                }

                return new UiNode
                {
                    Key = c.Id,
                    Role = UiRole.ListItem,
                    Name = title,
                    States = new UiStates { Selected = isRecording || waiting is not null },
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Column,
                        Padding = Edges.Symmetric(0.0, t.Space[2]),
                        Radius = t.Radius.Sm,
                        Background = isRecording || waiting is not null ? t.Color.State.Press : null,
                    },
                    Variants = new UiVariants
                    {
                        Hover = new UiPaintStyle { Background = t.Color.State.Hover },
                        FocusVisible = ring,
                    },
                    OnClick = _ =>
                    {
                        _pending = null;
                        _recording = c.Id;
                        _host.Rebuild();
                    },
                    OnKeyDown = e =>
                    {
                        if (!string.Equals(_recording, c.Id, StringComparison.Ordinal))
                        {
                            if (e.Chord != "Enter") return;
                            e.Stop();
                            _pending = null;
                            _recording = c.Id;
                            _host.Rebuild();
                            return;
                        }
                        var chord = Keymap.ParseChord(e.Chord);
                        if (chord is null) return;
                        e.Stop();
                        Record(c.Id, chord);
                    },
                    Children = rowChildren,
                };
            }).ToArray();

            var searchWidget = _byKeys
                ? new UiNode
                {
                    Key = "search-keys",
                    Name = msg.Get(I18nKeys.SettingsSearchByShortcut),
                    Focusable = true,
                    AutoFocus = true,
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        Height = t.Component.Input.Height,
                        Padding = Edges.Symmetric(0.0, t.Space[2]),
                        Radius = t.Component.Input.Radius,
                        Background = t.Component.Input.Fill,
                        Border = new UiBorder(t.Stroke.Hairline, t.Component.Input.Border),
                        Color = t.Component.Input.Text,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Outline = ring.Outline,
                    },
                    OnKeyDown = e =>
                    {
                        var chord = Keymap.ParseChord(e.Chord);
                        if (chord is null) return;
                        e.Stop();
                        _pressedKeys = chord;
                        _host.Rebuild();
                    },
                    Children =
                    [
                        _pressedKeys is null
                            ? Label("text", t.Type.Body, msg.Get(I18nKeys.SettingsPressShortcut), t.Color.Text.Tertiary)
                            : Label("text", t.Type.Body, _pressedKeys, t.Color.Text.Primary, verbatim: true),
                    ],
                }
                : EditorControls.FilterBox(ctx, new FilterBoxSpec(
                    Key: "search",
                    Name: msg.Get(I18nKeys.SettingsSearchKeymap),
                    Value: _query,
                    AutoFocus: _focusSearch,
                    OnChange: value =>
                    {
                        _query = value;
                        _host.Rebuild();
                    }));

            return
            [
                new UiNode
                {
                    Key = "tools",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = t.Space[2], FlexShrink = 0.0 },
                    Children =
                    [
                        searchWidget,
                        EditorControls.IconButton(t, new IconButtonSpec(
                            Key: "by-keys",
                            Icon: IconName.Keyboard,
                            Tooltip: new UiTooltip(msg.Get(I18nKeys.SettingsSearchByShortcut)),
                            On: _byKeys,
                            OnClick: _ =>
                            {
                                _byKeys = !_byKeys;
                                _pressedKeys = null;
                                _focusSearch = !_byKeys;
                                _host.Rebuild();
                            })),
                        SecondaryButton("reset-all", msg.Get(I18nKeys.CommonResetAll), () => Run("keymap.reset", new JsonObject())),
                    ],
                },
                Label("hint", t.Type.Caption, msg.Get(I18nKeys.SettingsKeymapHint), t.Color.Text.Tertiary),
                new UiNode
                {
                    Key = "list",
                    Role = UiRole.List,
                    Name = msg.Get(I18nKeys.SettingsPageKeymap),
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Column,
                        FlexGrow = 1.0,
                        MinHeight = 0.0,
                        Overflow = OverflowMode.Scroll,
                        ScrollAxis = ScrollAxis.Y,
                    },
                    Children = rows.Length > 0
                        ? rows
                        : [Label("empty", t.Type.Body, msg.Get(I18nKeys.SettingsNoMatchingShortcuts), t.Color.Text.Tertiary)],
                },
            ];
        }

        IReadOnlyList<UiNode> BuildViewport()
        {
            var v = _host.Viewport();
            var cell = v.FocusedCell >= 0 && v.FocusedCell < v.Viewports.Count ? v.Viewports[v.FocusedCell] : null;
            var mode = cell?.Mode ?? "lit";
            var speed = cell?.Camera?.Speed ?? DefaultCameraSpeed;

            return
            [
                Label("hint", t.Type.Caption, msg.Get(I18nKeys.SettingsViewportHint), t.Color.Text.Tertiary),
                Choice(
                    "view-mode",
                    msg.Get(I18nKeys.SettingsViewMode),
                    ViewModes.Select(static x => x.Mode),
                    mode,
                    static (m, value) => m.Get("viewport", ViewModes.FirstOrDefault(x => string.Equals(x.Mode, value, StringComparison.Ordinal)).MessageKey ?? "modeLit"),
                    "viewport.view-mode",
                    static value => new JsonObject { ["mode"] = value }),
                _fields.Number(ctx, new NumberFieldSpec(
                    Key: "camera-speed",
                    Label: msg.Get(I18nKeys.SettingsCameraSpeed),
                    Value: speed,
                    Number: new NumberSpec(Min: 0.05, Max: 200.0, Unit: "m/s"),
                    OnEdit: e =>
                    {
                        if (e.Phase is FieldPhase.Set or FieldPhase.Step or FieldPhase.End)
                            Run("viewport.camera-speed", new JsonObject { ["speed"] = e.Apply(speed) });
                    })),
                Section("snapping", msg.Get(I18nKeys.SettingsSnapping), [
                    Flag("snap", msg.Get(I18nKeys.ViewportSnap), v.Snap.Move.Enabled, "viewport.toggle-snap", "enabled"),
                    Choice(
                        "snap-step",
                        msg.Get(I18nKeys.SettingsSnapStep),
                        SnapSteps,
                        v.Snap.Move.Step,
                        static (m, value) => m.Format(I18nKeys.ViewportMeters, ("value", value)),
                        "viewport.snap-step",
                        static step => new JsonObject { ["step"] = step }),
                    Flag("angle-snap", msg.Get(I18nKeys.ViewportAngleSnap), v.Snap.Rotate.Enabled, "viewport.toggle-angle-snap", "enabled"),
                    Choice(
                        "angle-snap-step",
                        msg.Get(I18nKeys.SettingsAngleSnapStep),
                        AngleSteps,
                        v.Snap.Rotate.Step,
                        static (m, value) => m.Format(I18nKeys.ViewportDegrees, ("value", value)),
                        "viewport.angle-snap-step",
                        static step => new JsonObject { ["step"] = step }),
                ]),
                Section("show", msg.Get(I18nKeys.ViewportShow), [
                    Flag("grid", msg.Get(I18nKeys.ViewportShowGrid), v.Show.Grid, "viewport.toggle-grid", "visible"),
                    Flag("gizmos", msg.Get(I18nKeys.ViewportShowGizmos), v.Show.Gizmos, "viewport.toggle-gizmos", "visible"),
                    Flag("outline", msg.Get(I18nKeys.ViewportShowOutline), v.Show.Outline, "viewport.toggle-outline", "visible"),
                    Flag("stats", msg.Get(I18nKeys.ViewportShowStats), v.Show.Stats, "viewport.toggle-stats", "visible"),
                ]),
                Section("play", msg.Get(I18nKeys.SettingsPlay), [
                    Flag("focus-game-view", msg.Get(I18nKeys.CommandsPlayFocusGameView), _host.FocusGameView(), "play.toggle-focus-game-view", "enabled"),
                ]),
            ];
        }

        IReadOnlyList<UiNode> BuildUpscaling()
        {
            var feed = _host.Feed;
            var requested = feed.Upscaling;
            if (requested is null)
                return [Label("none", t.Type.Body, msg.Get(I18nKeys.SettingsNoUpscaling), t.Color.Text.Tertiary)];

            string UpscalerName(MessageCatalog m, string backend) =>
                string.Equals(backend, "auto", StringComparison.Ordinal)
                    ? m.Get(I18nKeys.SettingsUpscalerAuto)
                    : (StatusBarView.Upscalers.TryGetValue(backend, out var label) ? label : backend);

            UiNode ValueRow(string key, string name, string shown, UiColor? color = null) => Row(
                key,
                name,
                new UiNode
                {
                    Key = "value",
                    Text = TextOf(t.Type.Body, shown, verbatim: true),
                    Style = new UiStyle { Color = color ?? t.Color.Text.Secondary, FlexShrink = 0.0 },
                });

            var error = _host.UpscalingError();
            var running = feed.Upscaler;
            var list = new List<UiNode>(6)
            {
                Flag("enabled", msg.Get(I18nKeys.SettingsUpscalingEnabled), requested.Enabled, "viewport.upscaling", "enabled"),
                Choice(
                    "upscaler",
                    msg.Get(I18nKeys.SettingsUpscaler),
                    UpscalerChoices,
                    requested.Backend,
                    UpscalerName,
                    "viewport.upscaling",
                    static backend => new JsonObject { ["enabled"] = true, ["backend"] = backend }),
            };

            if (error is not null)
            {
                list.Add(new UiNode
                {
                    Key = "error",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = t.Space[2], AlignItems = AlignItems.Start },
                    Children =
                    [
                        Icon("icon", IconName.Error, t.Color.Status.Danger),
                        new UiNode
                        {
                            Key = "text",
                            Text = TextOf(t.Type.Caption, error, verbatim: true),
                            Style = new UiStyle { Color = t.Color.Status.Danger, FlexShrink = 1.0 },
                        },
                    ],
                });
            }

            list.Add(Choice(
                "quality",
                msg.Get(I18nKeys.SettingsQuality),
                UpscaleQualities,
                requested.Quality,
                static (m, q) => QualityMessageKeys.TryGetValue(q, out var k) ? m.Get("settings", k) : q,
                "viewport.upscaling",
                static quality => new JsonObject { ["enabled"] = true, ["quality"] = quality }));

            list.Add(ValueRow(
                "running",
                msg.Get(I18nKeys.SettingsUpscalingRunning),
                running is not null
                    ? msg.Format(I18nKeys.ShellUpscaling, ("name", UpscalerName(msg, running.Backend)), ("ratio", running.RenderScale))
                    : msg.Get(I18nKeys.SettingsUpscalingOff)));

            if (feed.Gpu is { } gpu)
            {
                list.Add(ValueRow(
                    "gpu",
                    msg.Get(I18nKeys.ShellGpuTitle),
                    gpu.Software
                        ? msg.Format(I18nKeys.ShellSoftwareAdapter, ("name", gpu.Name))
                        : msg.Format(I18nKeys.ShellGpu, ("name", gpu.Name), ("tier", gpu.Tier)),
                    gpu.Software ? t.Color.Status.Warning : t.Color.Text.Secondary));
            }

            return list;
        }

        IReadOnlyList<UiNode> pageContent = _page switch
        {
            "keymap" => BuildKeymap(),
            "viewport" => BuildViewport(),
            "upscaling" => BuildUpscaling(),
            _ => BuildAppearance(),
        };

        UiNode BuildTab(string p)
        {
            var on = string.Equals(p, _page, StringComparison.Ordinal);
            var title = PageTitle(msg, p);
            return new UiNode
            {
                Key = p,
                Role = UiRole.Tab,
                Name = title,
                States = new UiStates { Selected = on },
                AutoFocus = on,
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = t.Space[2],
                    Height = t.Size.FieldRow,
                    Padding = Edges.Symmetric(0.0, t.Space[2]),
                    Radius = t.Radius.Sm,
                    Color = on ? t.Color.Text.Primary : t.Color.Text.Secondary,
                    Background = on ? t.Color.State.Press : null,
                },
                Variants = new UiVariants
                {
                    Hover = new UiPaintStyle { Background = t.Color.State.Hover },
                    FocusVisible = ring,
                },
                OnFocus = () => Select(p),
                OnClick = _ => Select(p),
                Children = [Icon("icon", PageIcon(p)), Label("label", t.Type.Body, title)],
            };
        }

        var bottomDivider = new UiBorder(new Sides(0.0, 0.0, t.Stroke.Hairline, 0.0), t.Color.Border.Subtle);
        var rightDivider = new UiBorder(new Sides(0.0, t.Stroke.Hairline, 0.0, 0.0), t.Color.Border.Subtle);

        return Overlays.Modal(t, new ModalSpec(
            Key: "settings",
            Title: msg.Get(I18nKeys.SettingsTitle),
            Dismissable: true,
            OnCancel: Cancel,
            Children:
            [
                new UiNode
                {
                    Key = "frame",
                    Style = new UiStyle
                    {
                        Width = Math.Max(0.0, Math.Min(ModalWidth, winWidth - 2.0 * ModalMargin)),
                        Height = Math.Max(0.0, Math.Min(ModalHeight, winHeight - 2.0 * ModalMargin)),
                        FlexDirection = FlexDirection.Column,
                        Overflow = OverflowMode.Clip,
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "header",
                            Style = new UiStyle
                            {
                                FlexDirection = FlexDirection.Row,
                                AlignItems = AlignItems.Center,
                                Height = t.Space[12],
                                FlexShrink = 0.0,
                                Padding = new Edges(0.0, t.Space[2], 0.0, t.Space[5]),
                                Border = bottomDivider,
                            },
                            Children =
                            [
                                new UiNode
                                {
                                    Key = "title",
                                    Style = new UiStyle { FlexGrow = 1.0 },
                                    Children = [Label("text", t.Type.Title, msg.Get(I18nKeys.SettingsTitle), t.Color.Text.Primary)],
                                },
                                EditorControls.IconButton(t, new IconButtonSpec(
                                    Key: "close",
                                    Icon: IconName.Close,
                                    Tooltip: new UiTooltip(msg.Get(I18nKeys.CommonClose), Shortcut: "Escape"),
                                    Size: 28.0,
                                    OnClick: _ => Close())),
                            ],
                        },
                        new UiNode
                        {
                            Key = "body",
                            Style = new UiStyle { FlexDirection = FlexDirection.Row, FlexGrow = 1.0, MinHeight = 0.0 },
                            Children =
                            [
                                new UiNode
                                {
                                    Key = "pages",
                                    Role = UiRole.TabList,
                                    Name = msg.Get(I18nKeys.SettingsTitle),
                                    Style = new UiStyle
                                    {
                                        Width = NavWidth,
                                        FlexShrink = 0.0,
                                        FlexDirection = FlexDirection.Column,
                                        Gap = 2.0,
                                        Padding = t.Space[2],
                                        Border = rightDivider,
                                    },
                                    OnKeyDown = e =>
                                    {
                                        var by = e.Chord == "Down" ? 1 : e.Chord == "Up" ? -1 : 0;
                                        if (by == 0) return;
                                        e.Stop();
                                        var at = SettingsPages.IndexOf(_page, 0, StringComparer.Ordinal);
                                        var n = SettingsPages.Length;
                                        Select(SettingsPages[(at + by + n) % n]);
                                    },
                                    Children = SettingsPages.Select(BuildTab).ToArray(),
                                },
                                new UiNode
                                {
                                    Key = _page,
                                    Role = UiRole.Group,
                                    Name = PageTitle(msg, _page),
                                    Style = new UiStyle
                                    {
                                        FlexGrow = 1.0,
                                        FlexBasis = 0.0,
                                        MinWidth = 0.0,
                                        FlexDirection = FlexDirection.Column,
                                        Gap = t.Space[3],
                                        Padding = Edges.Symmetric(t.Space[4], t.Space[6]),
                                        Overflow = string.Equals(_page, "keymap", StringComparison.Ordinal) ? OverflowMode.Clip : OverflowMode.Scroll,
                                        ScrollAxis = string.Equals(_page, "keymap", StringComparison.Ordinal) ? null : ScrollAxis.Y,
                                    },
                                    Children = pageContent,
                                },
                            ],
                        },
                    ],
                },
            ]));
    }

    private static IconName PageIcon(string page) => page switch
    {
        "keymap" => IconName.Keyboard,
        "viewport" => IconName.Viewport,
        "upscaling" => IconName.Scale,
        _ => IconName.Theme,
    };

    private static string PageTitle(MessageCatalog msg, string page) => msg.Get("settings", page switch
    {
        "keymap" => "pageKeymap",
        "viewport" => "pageViewport",
        "upscaling" => "pageUpscaling",
        _ => "pageAppearance",
    });
}
