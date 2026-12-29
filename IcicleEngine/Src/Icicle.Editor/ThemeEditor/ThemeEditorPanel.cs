using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Themes;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.ThemeEditor;

/// <summary>Host contract wiring <see cref="ThemeEditorPanel"/> into the Editor shell.</summary>
public sealed record ThemeEditorHost(
    EditorFields Fields,
    Func<ThemeDefinition> Theme,
    Func<string?> Path,
    Func<bool> IsOpen,
    Func<string, JsonObject?, Task<CommandOutcome>> RunAsync,
    Func<InputBoxSpec, Task<string?>> InputBoxAsync,
    Func<QuickPickSpec<ColorTokenName>, Task<(bool Picked, ColorTokenName Value)>> QuickPickAsync,
    Func<string, Func<MessageCatalog, string>?> ValidateId,
    Action<EditorToast> Toast,
    Action Rebuild);

/// <summary>
/// The Theme Editor Panel: live in-memory draft of the active <see cref="ThemeDefinition"/>
/// with OKLCH seed editing, per-token overrides, live 34-pair WCAG contrast report,
/// save/save-as/revert/delete modal via <c>view.save-theme</c>, <c>view.theme</c>, and <c>view.delete-theme</c>.
/// </summary>
public sealed class ThemeEditorPanel : IEditorPanel
{
    internal const double LabelWidth = 84.0;

    private readonly ThemeEditorHost _host;
    private readonly Dictionary<string, object> _starts = new(StringComparer.Ordinal);
    private ThemeDefinition? _draft;
    private bool _confirming;
    private int _version;
    private ThemeDefinition? _lastHostTheme;
    private string? _lastHostPath;

    public ThemeEditorPanel(ThemeEditorHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <inheritdoc />
    public int Version => _version;

    /// <summary>Marks the panel's build boundary dirty (for example when owned <see cref="EditorFields"/> updates inline text).</summary>
    public void Invalidate() => _version++;

    /// <summary>The Theme the Editor displays: the active draft when editing the current theme.</summary>
    public ThemeDefinition Shown() => Editing() ?? _host.Theme();

    /// <summary>Whether an unsaved draft differs from the active Theme's serialized TOML.</summary>
    public bool Unsaved
    {
        get
        {
            var d = Editing();
            return d is not null &&
                !string.Equals(UserThemeCodec.ThemeFileText(d), UserThemeCodec.ThemeFileText(_host.Theme()), StringComparison.Ordinal);
        }
    }

    private ThemeDefinition? Editing()
    {
        var d = _draft;
        return d is not null && string.Equals(d.Id, _host.Theme().Id, StringComparison.Ordinal) ? d : null;
    }

    private void Bump()
    {
        _version++;
        _host.Rebuild();
    }

    private void Update(Func<ThemeDefinition, ThemeDefinition> change)
    {
        _draft = change(Shown());
        Bump();
    }

    private void Revert()
    {
        _draft = null;
        _starts.Clear();
        Bump();
    }

    private static double Round(double value, int digits) =>
        Math.Round(value, digits, MidpointRounding.AwayFromZero);

    private Action<FieldEdit<T>> Edit<T>(
        string key,
        Func<ThemeDefinition, T> get,
        Func<ThemeDefinition, T, ThemeDefinition> set) where T : notnull =>
        e =>
        {
            var now = get(Shown());
            var gesture = e.Phase is FieldPhase.Drag or FieldPhase.End or FieldPhase.Cancel;
            var start = gesture && _starts.TryGetValue(key, out var held) ? (T)held : now;
            if (e.Phase == FieldPhase.Drag) _starts[key] = start;
            else _starts.Remove(key);
            Update(d => set(d, e.Apply(start)));
        };

    private static Dictionary<ColorTokenName, UiColor> CopyOverrides(IReadOnlyDictionary<ColorTokenName, UiColor> source) =>
        new(source);

    private static JsonObject SaveArgs(ThemeDefinition d, string id, string name)
    {
        var s = d.Seeds;
        var colors = new JsonObject();
        foreach (var (token, c) in d.Overrides)
            colors[token.ToDotPath()] = ColorMath.ColorText(c);
        return new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["mode"] = s.Mode == ThemeMode.Dark ? "dark" : "light",
            ["base"] = new JsonObject
            {
                ["hue"] = s.Base.Hue,
                ["chroma"] = s.Base.Chroma,
            },
            ["accent"] = ColorMath.OklchText(s.Accent),
            ["highlight"] = ColorMath.OklchText(s.Highlight),
            ["contrast"] = s.Contrast,
            ["colors"] = colors,
        };
    }

    private async Task SaveAsync()
    {
        var d = Shown();
        var saved = await _host.RunAsync("view.save-theme", SaveArgs(d, d.Id, d.Name));
        if (saved.Ok) Revert();
    }

    private async Task SaveAsAsync()
    {
        var d = Shown();
        var id = await _host.InputBoxAsync(new InputBoxSpec(
            Placeholder: static m => m.Get(I18nKeys.CommandsNewThemeId),
            Validate: _host.ValidateId));
        if (id is null) return;
        var name = d.Source == ThemeSource.Builtin ? id : d.Name;
        var saved = await _host.RunAsync("view.save-theme", SaveArgs(d, id, name));
        if (saved.Ok && (await _host.RunAsync("view.theme", new JsonObject { ["theme"] = id })).Ok)
            Revert();
    }

    private async Task AddOverrideAsync()
    {
        var d = Shown();
        var color = ColorTokenDerivation.Derive(d.Seeds, d.Overrides).Color;
        var items = new List<QuickPickItem<ColorTokenName>>();
        foreach (var token in ColorTokenNames.All)
        {
            if (d.Overrides.ContainsKey(token)) continue;
            var path = token.ToDotPath();
            items.Add(new QuickPickItem<ColorTokenName>(path, token, _ => path));
        }
        var (picked, chosen) = await _host.QuickPickAsync(new QuickPickSpec<ColorTokenName>(
            Placeholder: static m => m.Get(I18nKeys.ThemeEditorSearchTokens),
            Items: items));
        if (!picked) return;
        Update(x =>
        {
            var next = CopyOverrides(x.Overrides);
            next[chosen] = color.Get(chosen);
            return x with { Overrides = next };
        });
    }

    /// <summary>Redraws when the active Theme or its file changed; drops the draft if the panel closed or another theme became active, toasting when unsaved.</summary>
    public void Frame(PanelFrame frame)
    {
        var (theme, path) = (_host.Theme(), _host.Path());
        if (!ReferenceEquals(theme, _lastHostTheme) || !string.Equals(path, _lastHostPath, StringComparison.Ordinal))
        {
            _lastHostTheme = theme;
            _lastHostPath = path;
            Bump();
        }
        if (_draft is null) return;
        var sameTheme = string.Equals(_draft.Id, _host.Theme().Id, StringComparison.Ordinal);
        if (sameTheme && _host.IsOpen()) return;
        var wasUnsaved = Unsaved || !sameTheme;
        var name = _draft.Name;
        Revert();
        if (wasUnsaved)
        {
            _host.Toast(new EditorToast(
                ToastKind.Info,
                m => m.Format(I18nKeys.ThemeEditorDiscarded, ("name", name))));
        }
    }

    private static UiNode Heading(DesignTokens t, string key, string text, UiNode? tail = null)
    {
        var children = new List<UiNode>(2)
        {
            new()
            {
                Key = "text",
                Text = new UiText(text, EditorControls.TextStyleOf(t.Type.Heading)),
                Style = new UiStyle { FlexGrow = 1.0, Color = t.Color.Text.Primary },
            },
        };
        if (tail is not null) children.Add(tail);
        return new UiNode
        {
            Key = key,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 8.0,
                Padding = new Edges(12.0, t.Size.Pad.Panel, 4.0, t.Size.Pad.Panel),
            },
            Children = children,
        };
    }

    private static UiNode Caption(DesignTokens t, string key, string text, UiColor color, Edges? padding = null) =>
        new()
        {
            Key = key,
            Text = new UiText(text, EditorControls.TextStyleOf(t.Type.Caption), Wrap: TextWrap.Word),
            Style = new UiStyle { Color = color, Padding = padding },
        };

    private UiNode RemoveButton(BuildContext ctx, ColorTokenName token)
    {
        var t = ctx.Tokens;
        var btn = EditorControls.IconButton(t, new IconButtonSpec(
            Key: "remove",
            Icon: IconName.Close,
            Tooltip: new UiTooltip(ctx.Messages.Get(I18nKeys.ThemeEditorRemoveOverride)),
            Color: t.Color.Text.Tertiary,
            Size: t.Size.ControlSm,
            OnClick: _ => Update(x =>
            {
                var next = CopyOverrides(x.Overrides);
                next.Remove(token);
                return x with { Overrides = next };
            })));
        return btn with
        {
            Style = btn.Style! with { Margin = new Edges(0.0, t.Size.Pad.Panel - 4.0, 0.0, 0.0) },
        };
    }

    private static UiNode ActionButton(
        DesignTokens t,
        string key,
        string label,
        Action onClick,
        bool primary = false,
        bool disabled = false)
    {
        var (fill, hover, press, textColor) = primary
            ? (t.Component.ButtonPrimary.Fill, t.Component.ButtonPrimary.Hover, t.Component.ButtonPrimary.Press, t.Component.ButtonPrimary.Text)
            : (t.Component.Button.Fill, t.Component.Button.Hover, t.Component.Button.Press, t.Component.Button.Text);
        return new UiNode
        {
            Key = key,
            Role = UiRole.Button,
            Name = label,
            States = new UiStates { Disabled = disabled },
            Style = new UiStyle
            {
                Height = t.Component.Button.Height,
                Padding = Edges.Symmetric(0.0, t.Component.Button.PadX),
                FlexShrink = 0.0,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Radius = t.Component.Button.Radius,
                Background = fill,
                Color = disabled ? t.Color.Text.Disabled : textColor,
            },
            Variants = new UiVariants
            {
                Hover = new UiPaintStyle { Background = hover },
                Press = new UiPaintStyle { Background = press },
                FocusVisible = EditorControls.FocusRing(t),
            },
            OnClick = disabled ? null : _ => onClick(),
            Children =
            [
                new UiNode
                {
                    Key = "label",
                    Text = new UiText(label, EditorControls.TextStyleOf(t.Type.BodyStrong)),
                },
            ],
        };
    }

    private UiNode ModeRow(BuildContext ctx, ThemeMode mode)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;

        UiNode Segment(ThemeMode value, string key, string label)
        {
            var on = value == mode;
            return new UiNode
            {
                Key = key,
                Role = UiRole.Radio,
                Name = label,
                States = new UiStates { Checked = on ? UiCheckedState.Checked : UiCheckedState.Unchecked },
                Style = new UiStyle
                {
                    FlexGrow = 1.0,
                    FlexBasis = 0.0,
                    Height = t.Size.Control - 4.0,
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Radius = t.Radius.Sm - 1.0,
                    Color = on ? t.Color.Text.Primary : t.Color.Text.Secondary,
                    Background = on ? t.Component.Button.Fill : null,
                },
                Variants = new UiVariants
                {
                    Hover = new UiPaintStyle { Color = t.Color.Text.Primary },
                    FocusVisible = EditorControls.FocusRing(t),
                },
                OnClick = _ => Update(d => d with { Seeds = d.Seeds with { Mode = value } }),
                Children =
                [
                    new UiNode
                    {
                        Key = "label",
                        Text = new UiText(label, EditorControls.TextStyleOf(on ? t.Type.BodyStrong : t.Type.Body)),
                    },
                ],
            };
        }

        return new UiNode
        {
            Key = "mode",
            Style = new UiStyle
            {
                Height = t.Size.FieldRow,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = t.Size.Gap.Inline,
                Padding = new Edges(0.0, t.Size.Pad.Panel + EditorFields.ResetGap + EditorFields.ResetSlot, 0.0, t.Size.Pad.Panel),
            },
            Children =
            [
                new UiNode
                {
                    Key = "label",
                    Text = new UiText(msg.Get(I18nKeys.ThemeEditorMode), EditorControls.TextStyleOf(t.Type.Body)),
                    Style = new UiStyle { Width = LabelWidth, FlexShrink = 0.0, Color = t.Color.Text.Secondary },
                },
                new UiNode
                {
                    Key = "segments",
                    Role = UiRole.RadioGroup,
                    Name = msg.Get(I18nKeys.ThemeEditorMode),
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        Height = t.Size.Control,
                        FlexDirection = FlexDirection.Row,
                        Padding = 2.0,
                        Radius = t.Radius.Sm,
                        Background = t.Color.Surface.Input,
                        Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                    },
                    Children =
                    [
                        Segment(ThemeMode.Dark, "dark", msg.Get(I18nKeys.ThemeEditorDark)),
                        Segment(ThemeMode.Light, "light", msg.Get(I18nKeys.ThemeEditorLight)),
                    ],
                },
            ],
        };
    }

    private UiNode DeleteModal(BuildContext ctx, ThemeDefinition d)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        void Close()
        {
            _confirming = false;
            Bump();
        }
        void Remove()
        {
            _confirming = false;
            _draft = null;
            EditorAsync.Track(_host.RunAsync("view.delete-theme", new JsonObject { ["id"] = d.Id }), "cmd:view.delete-theme");
            Bump();
        }
        var title = msg.Format(I18nKeys.ThemeEditorDeleteTitle, ("name", d.Name));
        return Overlays.Modal(t, new ModalSpec(
            Key: "delete-modal",
            Title: title,
            OnCancel: Close,
            Dismissable: true,
            OnConfirm: Remove,
            Children:
            [
                new UiNode
                {
                    Key = "content",
                    Style = new UiStyle
                    {
                        Width = 360.0,
                        FlexDirection = FlexDirection.Column,
                        Gap = 8.0,
                        Padding = 16.0,
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "title",
                            Text = new UiText(title, EditorControls.TextStyleOf(t.Type.Title)),
                            Style = new UiStyle { Color = t.Color.Text.Primary },
                        },
                        new UiNode
                        {
                            Key = "body",
                            Text = new UiText(
                                msg.Format(I18nKeys.ThemeEditorDeleteBody, ("path", _host.Path() ?? d.Id)),
                                EditorControls.TextStyleOf(t.Type.Body)),
                            Style = new UiStyle { Color = t.Color.Text.Secondary },
                        },
                    ],
                },
                new UiNode
                {
                    Key = "buttons",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        JustifyContent = JustifyContent.End,
                        Gap = 8.0,
                        Padding = new Edges(0.0, 16.0, 16.0, 16.0),
                    },
                    Children =
                    [
                        ActionButton(t, "cancel", msg.Get(I18nKeys.CommonCancel), Close),
                        ActionButton(t, "confirm", msg.Get(I18nKeys.ThemeEditorDeleteTheme), Remove, primary: true),
                    ],
                },
            ]));
    }

    /// <inheritdoc />
    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var fmt = ctx.Formatters;
        var fields = _host.Fields;
        _lastHostTheme = _host.Theme();
        _lastHostPath = _host.Path();
        var d = Shown();
        var s = d.Seeds;
        var builtin = d.Source == ThemeSource.Builtin;
        var derived = ColorTokenDerivation.Derive(s, d.Overrides);
        var checks = derived.Contrast.ToArray();
        Array.Sort(checks, static (a, b) =>
        {
            var passCmp = (a.Pass ? 1 : 0).CompareTo(b.Pass ? 1 : 0);
            if (passCmp != 0) return passCmp;
            return (a.Ratio / a.Floor).CompareTo(b.Ratio / b.Floor);
        });
        var failing = 0;
        foreach (var c in checks)
        {
            if (!c.Pass) failing++;
        }

        var tokenStyle = EditorControls.TextStyleOf(t.Type.Caption) with { Family = "mono" };
        var dirty = Unsaved;

        var bodyChildren = new List<UiNode>
        {
            fields.Text(ctx, new TextFieldSpec(
                Key: "name",
                Label: msg.Get(I18nKeys.ThemeEditorName),
                Value: d.Name,
                OnEdit: e => Update(x =>
                {
                    var applied = e.Apply(x.Name);
                    return x with { Name = string.IsNullOrEmpty(applied) ? x.Name : applied };
                }))),
            ModeRow(ctx, s.Mode),
        };

        if (builtin)
        {
            bodyChildren.Add(Caption(
                t,
                "builtin-note",
                msg.Get(I18nKeys.ThemeEditorBuiltinNote),
                t.Color.Text.Tertiary,
                new Edges(0.0, t.Size.Pad.Panel, 4.0, t.Size.Pad.Panel + LabelWidth + t.Size.Gap.Inline)));
        }

        bodyChildren.Add(Heading(t, "seeds", msg.Get(I18nKeys.ThemeEditorSeeds)));
        bodyChildren.Add(fields.Number(ctx, new NumberFieldSpec(
            Key: "hue",
            Label: msg.Get(I18nKeys.ThemeEditorBaseHue),
            Value: s.Base.Hue,
            Number: new NumberSpec(Integer: true, Min: 0.0, Max: 359.0, SoftMin: 0.0, SoftMax: 359.0),
            OnEdit: Edit(
                "hue",
                static x => x.Seeds.Base.Hue,
                static (x, v) => x with { Seeds = x.Seeds with { Base = x.Seeds.Base with { Hue = Round(v, 0) } } }))));
        bodyChildren.Add(fields.Number(ctx, new NumberFieldSpec(
            Key: "chroma",
            Label: msg.Get(I18nKeys.ThemeEditorBaseChroma),
            Value: s.Base.Chroma,
            Number: new NumberSpec(Min: 0.0, Max: 0.04, SoftMin: 0.0, SoftMax: 0.04, Decimals: 3),
            OnEdit: Edit(
                "chroma",
                static x => x.Seeds.Base.Chroma,
                static (x, v) => x with { Seeds = x.Seeds with { Base = x.Seeds.Base with { Chroma = Round(v, 3) } } }))));
        bodyChildren.Add(fields.Color(ctx, new ColorFieldSpec(
            Key: "accent",
            Label: msg.Get(I18nKeys.ThemeEditorAccent),
            Value: s.Accent,
            Format: ColorFormat.Oklch,
            OnEdit: Edit(
                "accent",
                static x => x.Seeds.Accent,
                static (x, v) => x with { Seeds = x.Seeds with { Accent = v } }))));
        bodyChildren.Add(fields.Color(ctx, new ColorFieldSpec(
            Key: "highlight",
            Label: msg.Get(I18nKeys.ThemeEditorHighlight),
            Value: s.Highlight,
            Format: ColorFormat.Oklch,
            OnEdit: Edit(
                "highlight",
                static x => x.Seeds.Highlight,
                static (x, v) => x with { Seeds = x.Seeds with { Highlight = v } }))));
        bodyChildren.Add(fields.Number(ctx, new NumberFieldSpec(
            Key: "contrast",
            Label: msg.Get(I18nKeys.ThemeEditorContrast),
            Value: s.Contrast,
            Number: new NumberSpec(Min: 0.0, Max: 1.0, SoftMin: 0.0, SoftMax: 1.0),
            OnEdit: Edit(
                "contrast",
                static x => x.Seeds.Contrast,
                static (x, v) => x with { Seeds = x.Seeds with { Contrast = Round(v, 2) } }))));

        bodyChildren.Add(Heading(t, "overrides", msg.Get(I18nKeys.ThemeEditorOverrides)));
        if (d.Overrides.Count == 0)
        {
            bodyChildren.Add(Caption(
                t,
                "none",
                msg.Get(I18nKeys.ThemeEditorNoOverrides),
                t.Color.Text.Tertiary,
                Edges.Symmetric(4.0, t.Size.Pad.Panel)));
        }
        else
        {
            foreach (var (token, color) in d.Overrides)
            {
                var tok = token;
                var initialColor = color;
                var dotPath = tok.ToDotPath();
                var ovKey = $"override-{dotPath}";
                bodyChildren.Add(new UiNode
                {
                    Key = ovKey,
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "field",
                            Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0 },
                            Children =
                            [
                                fields.Color(ctx, new ColorFieldSpec(
                                    Key: ovKey,
                                    Label: dotPath,
                                    Value: initialColor,
                                    OnEdit: Edit(
                                        ovKey,
                                        x => x.Overrides.TryGetValue(tok, out var cur) ? cur : initialColor,
                                        (x, v) =>
                                        {
                                            var next = CopyOverrides(x.Overrides);
                                            next[tok] = v;
                                            return x with { Overrides = next };
                                        }))),
                            ],
                        },
                        RemoveButton(ctx, tok),
                    ],
                });
            }
        }

        bodyChildren.Add(new UiNode
        {
            Key = "add",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, Padding = Edges.Symmetric(4.0, t.Size.Pad.Panel) },
            Children =
            [
                ActionButton(t, "add-override", msg.Get(I18nKeys.ThemeEditorAddOverride), () => EditorAsync.Track(AddOverrideAsync(), "theme.add_override")),
            ],
        });

        bodyChildren.Add(Heading(
            t,
            "report-heading",
            msg.Get(I18nKeys.ThemeEditorReport),
            Caption(
                t,
                "summary",
                failing == 0
                    ? msg.Format(I18nKeys.ThemeEditorAllPass, ("count", checks.Length))
                    : msg.Format(I18nKeys.ThemeEditorFailing, ("count", failing)),
                failing == 0 ? t.Color.Text.Secondary : t.Color.Status.Danger)));

        var reportRows = new UiNode[checks.Length];
        for (var i = 0; i < checks.Length; i++)
        {
            var c = checks[i];
            var fg = c.Fg.ToDotPath();
            var bg = c.Bg.ToDotPath();
            var ratioStr = fmt.Decimal(c.Ratio, 2);
            var floorStr = c.Floor.ToString(CultureInfo.InvariantCulture);
            var shortBg = bg.StartsWith("surface.", StringComparison.Ordinal) ? bg["surface.".Length..] : bg;
            var name = msg.Format(
                c.Pass ? I18nKeys.ThemeEditorPass : I18nKeys.ThemeEditorFail,
                ("fg", fg),
                ("bg", bg),
                ("ratio", ratioStr),
                ("floor", floorStr));
            reportRows[i] = new UiNode
            {
                Key = $"{fg}|{bg}",
                Role = UiRole.ListItem,
                Name = name,
                Style = new UiStyle
                {
                    Height = t.Size.Row,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 8.0,
                },
                Children =
                [
                    EditorControls.IconNode("icon", c.Pass ? IconName.Success : IconName.Error, t.Size.IconSm, new UiStyle
                    {
                        FlexShrink = 0.0,
                        Color = c.Pass ? t.Color.Status.Success : t.Color.Status.Danger,
                    }),
                    new UiNode
                    {
                        Key = "pair",
                        Text = new UiText($"{fg} / {shortBg}", tokenStyle, Verbatim: true),
                        Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0, Color = t.Color.Text.Secondary },
                    },
                    new UiNode
                    {
                        Key = "ratio",
                        Text = new UiText(ratioStr, tokenStyle, Verbatim: true),
                        Style = new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Primary },
                    },
                    new UiNode
                    {
                        Key = "floor",
                        Text = new UiText(msg.Format(I18nKeys.ThemeEditorMinimum, ("floor", floorStr)), tokenStyle, Align: TextAlign.End),
                        Style = new UiStyle { Width = 40.0, FlexShrink = 0.0, Color = t.Color.Text.Tertiary },
                    },
                ],
            };
        }

        bodyChildren.Add(new UiNode
        {
            Key = "report",
            Role = UiRole.List,
            Name = msg.Get(I18nKeys.ThemeEditorReport),
            Style = new UiStyle { FlexDirection = FlexDirection.Column, Padding = Edges.Symmetric(0.0, t.Size.Pad.Panel) },
            Children = reportRows,
        });

        var actionChildren = new List<UiNode>();
        if (dirty)
        {
            actionChildren.Add(EditorControls.IconNode("dot", IconName.Unsaved, t.Size.IconSm, new UiStyle
            {
                FlexShrink = 0.0,
                Color = t.Color.Text.Secondary,
            }));
            actionChildren.Add(Caption(t, "unsaved", msg.Get(I18nKeys.ThemeEditorUnsaved), t.Color.Text.Secondary));
        }
        actionChildren.Add(new UiNode { Key = "spacer", Style = new UiStyle { FlexGrow = 1.0 } });
        if (!builtin)
        {
            actionChildren.Add(ActionButton(t, "delete", msg.Get(I18nKeys.CommonDelete), () =>
            {
                _confirming = true;
                Bump();
            }));
        }
        actionChildren.Add(ActionButton(t, "revert", msg.Get(I18nKeys.CommonRevert), Revert, disabled: !dirty));
        actionChildren.Add(ActionButton(t, "save-as", msg.Get(I18nKeys.CommonSaveAs), () => EditorAsync.Track(SaveAsAsync(), "theme.save_as"), primary: builtin));
        if (!builtin)
        {
            actionChildren.Add(ActionButton(t, "save", msg.Get(I18nKeys.CommonSave), () => EditorAsync.Track(SaveAsync(), "theme.save"), primary: true));
        }

        var rootChildren = new List<UiNode>(3)
        {
            new()
            {
                Key = "body",
                Style = new UiStyle
                {
                    FlexGrow = 1.0,
                    MinHeight = 0.0,
                    FlexDirection = FlexDirection.Column,
                    Overflow = OverflowMode.Scroll,
                    ScrollAxis = ScrollAxis.Y,
                    Padding = Edges.Symmetric(4.0, 0.0),
                },
                Children = bodyChildren,
            },
            new()
            {
                Key = "actions",
                Style = new UiStyle
                {
                    FlexShrink = 0.0,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 8.0,
                    Padding = Edges.Symmetric(12.0, t.Size.Pad.Panel),
                },
                Children = actionChildren,
            },
        };
        if (_confirming)
            rootChildren.Add(DeleteModal(ctx, d));

        return new UiNode
        {
            Key = "theme-editor",
            Style = new UiStyle { FlexGrow = 1.0, MinHeight = 0.0, FlexDirection = FlexDirection.Column },
            OnKeyDown = e =>
            {
                if (e.Chord != "Escape" || Editing() is null) return;
                e.Stop();
                Revert();
            },
            Children = rootChildren,
        };
    }
}
