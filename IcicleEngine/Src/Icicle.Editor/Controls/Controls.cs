using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Controls;

public enum ButtonVariant
{
    Secondary,
    Primary,
    Ghost,
}

public readonly record struct ActionLookResult(
    bool Disabled,
    UiStates States,
    UiStyle Style,
    UiVariants Variants);

public sealed record ButtonSpec(
    string Key,
    string Label,
    Action<UiPointerEvent>? OnClick = null,
    ButtonVariant Variant = ButtonVariant.Secondary,
    IconName? Icon = null,
    UiTooltip? Tooltip = null,
    bool Disabled = false,
    bool Focusable = true,
    double? Height = null,
    UiStyle? Style = null);

public sealed record IconButtonSpec(
    string Key,
    IconName Icon,
    UiTooltip Tooltip,
    bool? On = null,
    UiColor? Color = null,
    double? Size = null,
    int? Glyph = null,
    bool Focusable = true,
    Action<UiPointerEvent>? OnClick = null,
    Action<UiPointerEvent>? OnPointerDown = null,
    Action<UiPointerEvent>? OnPointerMove = null,
    Action<UiPointerEvent>? OnPointerUp = null);

public sealed record ToggleSpec(
    string Key,
    string Name,
    bool Checked,
    Action<bool> OnChange,
    bool Disabled = false,
    UiTooltip? Tooltip = null);

/// <param name="Hint">What it is for, in one line under the title.</param>
/// <param name="Strong">Whether the title stands out, as that of a value that was changed does.</param>
public sealed record CardRowSpec(
    string Key,
    string Title,
    string? Hint = null,
    IconName? Icon = null,
    UiColor? IconColor = null,
    bool Strong = false,
    bool Disabled = false,
    bool TitleVerbatim = false,
    bool HintVerbatim = false,
    UiTooltip? Tooltip = null);

public sealed record SegmentedOption(string Value, string Label, IconName? Icon = null, UiTooltip? Tooltip = null);

public sealed record SegmentedSpec(
    string Key,
    string Name,
    string Value,
    IReadOnlyList<SegmentedOption> Options,
    Action<string> OnChange,
    bool Disabled = false);

public sealed record ChromeButtonSpec(
    string Key,
    UiTooltip Tooltip,
    Action OnClick,
    string? Name = null,
    IconName? Icon = null,
    string? Label = null,
    bool Verbatim = false,
    bool Chevron = false,
    bool? On = null,
    UiColor? Color = null,
    Edges? Padding = null,
    IReadOnlyList<UiVectorStroke>? Drawing = null);

public sealed record FilterBoxSpec(
    string Key,
    string Name,
    string Value,
    Action<string> OnChange,
    UiStyle? Style = null,
    bool AutoFocus = false,
    Action? OnFocus = null,
    Action? OnEscape = null);

/// <summary>Shared reusable Editor UI primitive controls built over <see cref="UiNode"/> and <see cref="DesignTokens"/>.</summary>
public static class EditorControls
{
    private const double MinHitSize = 20.0;

    /// <summary>Converts a <see cref="TypeToken"/> into a <see cref="Icicle.Text.TextStyle"/>.</summary>
    public static TextStyle TextStyleOf(TypeToken token, IReadOnlyList<string>? features = null) =>
        new(
            Family: token.FontFamily == UiFontFamily.Mono ? "mono" : "ui",
            Size: token.FontSize,
            LineHeight: token.LineHeight,
            Weight: token.FontWeight switch
            {
                UiFontWeight.Semibold => 500.0,
                UiFontWeight.Bold => 600.0,
                _ => 400.0,
            },
            Features: features);

    /// <summary>Creates a <see cref="UiNode"/> rendering a single icon glyph.</summary>
    public static UiNode IconNode(string? key, IconName name, int size = 16, UiStyle? style = null) =>
        new()
        {
            Key = key,
            Icon = UiIcons.Icon(name, size),
            Style = style,
        };

    /// <summary>Creates a hover background variant composited over <paramref name="background"/>.</summary>
    public static UiVariants RowHover(DesignTokens tokens, UiColor? background = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        return new UiVariants
        {
            Hover = new UiPaintStyle
            {
                Background = background is { } bg
                    ? ColorMath.Composite(tokens.Color.State.Hover, bg)
                    : tokens.Color.State.Hover,
            },
        };
    }

    /// <summary>Computes rest, hover, press, toggled, and disabled styles for an action button.</summary>
    public static ActionLookResult ActionLook(
        DesignTokens tokens,
        UiTooltip tooltip,
        UiColor color,
        bool? on = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(tooltip);
        var hover = tokens.Color.State.Hover;
        var press = tokens.Color.State.Press;
        var isOn = on == true;
        var disabled = tooltip.Reason is not null;
        UiColor Over(UiColor veil) => isOn ? ColorMath.Composite(veil, press) : veil;
        var lit = isOn ? tokens.Color.Accent.Base : tokens.Color.Text.Primary;

        return new ActionLookResult(
            Disabled: disabled,
            States: new UiStates
            {
                Checked = on.HasValue ? (isOn ? UiCheckedState.Checked : UiCheckedState.Unchecked) : null,
                Disabled = disabled ? true : null,
            },
            Style: new UiStyle
            {
                Color = disabled ? tokens.Color.Text.Disabled : isOn ? tokens.Color.Accent.Base : color,
                Background = isOn ? press : null,
            },
            Variants: disabled
                ? new UiVariants()
                : new UiVariants
                {
                    Hover = new UiPaintStyle { Background = Over(hover), Color = lit },
                    Press = new UiPaintStyle { Background = Over(press), Color = lit },
                });
    }

    /// <summary>Standard text (and optional icon) button supporting Primary, Secondary, and Ghost variants.</summary>
    public static UiNode Button(DesignTokens tokens, ButtonSpec spec)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);
        var (fill, hover, press, text) = spec.Variant switch
        {
            ButtonVariant.Primary => (
                tokens.Component.ButtonPrimary.Fill,
                tokens.Component.ButtonPrimary.Hover,
                tokens.Component.ButtonPrimary.Press,
                tokens.Component.ButtonPrimary.Text),
            ButtonVariant.Ghost => (
                tokens.Component.ButtonGhost.Fill,
                tokens.Component.ButtonGhost.Hover,
                tokens.Component.ButtonGhost.Press,
                tokens.Component.ButtonGhost.Text),
            _ => (
                tokens.Component.Button.Fill,
                tokens.Component.Button.Hover,
                tokens.Component.Button.Press,
                tokens.Component.Button.Text),
        };
        var disabled = spec.Disabled || spec.Tooltip?.Reason is not null;
        var fg = disabled ? tokens.Color.Text.Disabled : text;
        var children = new List<UiNode>(2);
        if (spec.Icon is { } ic)
            children.Add(IconNode("icon", ic, tokens.Size.IconSm, new UiStyle { Color = fg }));
        children.Add(new UiNode
        {
            Key = "label",
            Text = new UiText(spec.Label, TextStyleOf(spec.Variant == ButtonVariant.Primary ? tokens.Type.BodyStrong : tokens.Type.Body)),
            Style = new UiStyle { Color = fg },
        });
        var baseStyle = new UiStyle
        {
            FlexDirection = FlexDirection.Row,
            AlignItems = AlignItems.Center,
            JustifyContent = JustifyContent.Center,
            FlexShrink = 0,
            Gap = 4.0,
            Height = spec.Height ?? tokens.Component.Button.Height,
            Padding = Edges.Symmetric(0.0, tokens.Component.Button.PadX),
            Radius = tokens.Component.Button.Radius,
            Background = fill,
            Color = fg,
        };
        return new UiNode
        {
            Key = spec.Key,
            Role = UiRole.Button,
            Name = spec.Label,
            Focusable = spec.Focusable,
            Tooltip = spec.Tooltip,
            States = disabled ? new UiStates { Disabled = true } : null,
            Style = MergeStyle(baseStyle, spec.Style),
            Variants = disabled
                ? new UiVariants()
                : new UiVariants
                {
                    Hover = new UiPaintStyle { Background = hover },
                    Press = new UiPaintStyle { Background = press },
                    FocusVisible = FocusRing(tokens),
                },
            OnClick = disabled ? null : spec.OnClick,
            Children = children,
        };
    }

    /// <summary>Square icon-only button with minimum 20 px hit slop.</summary>
    public static UiNode IconButton(DesignTokens tokens, IconButtonSpec spec)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);
        var size = spec.Size ?? tokens.Size.Control;
        var color = spec.Color ?? tokens.Color.Text.Secondary;
        var look = ActionLook(tokens, spec.Tooltip, color, spec.On);
        return new UiNode
        {
            Key = spec.Key,
            Role = UiRole.Button,
            Name = spec.Tooltip.Title,
            Focusable = spec.Focusable,
            States = look.States,
            Tooltip = spec.Tooltip,
            HitSlop = size < MinHitSize ? (MinHitSize - size) / 2.0 : null,
            Style = look.Style with
            {
                Width = size,
                Height = size,
                FlexShrink = 0,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Radius = tokens.Radius.Sm,
            },
            Variants = look.Variants,
            Children = [IconNode("icon", spec.Icon, spec.Glyph ?? tokens.Size.Icon)],
            OnClick = spec.OnClick,
            OnPointerDown = spec.OnPointerDown,
            OnPointerMove = spec.OnPointerMove,
            OnPointerUp = spec.OnPointerUp,
        };
    }

    /// <summary>On/off pill switch control.</summary>
    public static UiNode Switch(DesignTokens tokens, ToggleSpec spec)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);
        var trackW = 28.0;
        var trackH = 16.0;
        var thumb = 12.0;
        var pad = 2.0;
        var bg = spec.Disabled
            ? tokens.Color.Surface.Control
            : spec.Checked ? tokens.Color.Accent.Solid : tokens.Color.Surface.Input;
        var knob = spec.Disabled
            ? tokens.Color.Text.Disabled
            : spec.Checked ? tokens.Color.Text.OnAccent : tokens.Color.Text.Secondary;

        return new UiNode
        {
            Key = spec.Key,
            Role = UiRole.Switch,
            Name = spec.Name,
            Tooltip = spec.Tooltip,
            States = new UiStates
            {
                Checked = spec.Checked ? UiCheckedState.Checked : UiCheckedState.Unchecked,
                Disabled = spec.Disabled ? true : null,
            },
            Style = new UiStyle
            {
                Width = trackW,
                Height = trackH,
                FlexShrink = 0,
                Radius = tokens.Radius.Full,
                Background = bg,
                Border = spec.Checked ? null : new UiBorder(tokens.Stroke.Hairline, tokens.Color.Border.Default),
                Position = PositionMode.Relative,
            },
            Variants = spec.Disabled ? new UiVariants() : new UiVariants { FocusVisible = FocusRing(tokens) },
            OnClick = spec.Disabled ? null : _ => spec.OnChange(!spec.Checked),
            Children =
            [
                new UiNode
                {
                    Key = "thumb",
                    LayoutTransition = true,
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Top = pad,
                        Left = spec.Checked ? trackW - thumb - pad : pad,
                        Width = thumb,
                        Height = thumb,
                        Radius = tokens.Radius.Full,
                        Background = knob,
                    },
                },
            ],
        };
    }

    /// <summary>Rows in one frame, with a line between them.</summary>
    public static UiNode Card(DesignTokens tokens, string key, IReadOnlyList<UiNode> rows)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(rows);
        var line = new UiBorder(new Sides(tokens.Stroke.Hairline, 0.0, 0.0, 0.0), tokens.Color.Border.Subtle);
        return new UiNode
        {
            Key = key,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                FlexShrink = 0.0,
                Radius = tokens.Radius.Md,
                Border = new UiBorder(tokens.Stroke.Hairline, tokens.Color.Border.Subtle),
                Overflow = OverflowMode.Clip,
            },
            Children = [.. rows.Select((row, at) => at == 0 ? row : row with { Style = (row.Style ?? new UiStyle()) with { Border = line } })],
        };
    }

    /// <summary>One row of a <see cref="Card"/>: what it is about on the left, and <paramref name="right"/>, which shows or changes it, at the right edge.</summary>
    public static UiNode CardRow(DesignTokens tokens, CardRowSpec spec, params IReadOnlyList<UiNode> right)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);
        UiNode Line(string key, TypeToken type, string text, UiColor color, bool verbatim) => new()
        {
            Key = key,
            Text = new UiText(text, TextStyleOf(type), Verbatim: verbatim, MaxLines: 1),
            Style = new UiStyle { MinWidth = 0.0, Color = spec.Disabled ? tokens.Color.Text.Disabled : color },
        };
        return new UiNode
        {
            Key = spec.Key,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = tokens.Space[3],
                Height = spec.Hint is null ? 40.0 : 52.0,
                FlexShrink = 0.0,
                Padding = Edges.Symmetric(0.0, tokens.Space[4]),
            },
            Children =
            [
                .. spec.Icon is { } icon ? (UiNode[])[IconNode("icon", icon, tokens.Size.Icon, new UiStyle { Color = spec.IconColor })] : [],
                new UiNode
                {
                    Key = "label",
                    Tooltip = spec.Tooltip,
                    Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = 2.0, FlexGrow = 1.0, FlexBasis = 0.0, MinWidth = 0.0 },
                    Children =
                    [
                        Line("text", spec.Strong ? tokens.Type.BodyStrong : tokens.Type.Body, spec.Title, tokens.Color.Text.Primary, spec.TitleVerbatim),
                        .. spec.Hint is { } hint ? (UiNode[])[Line("hint", tokens.Type.Caption, hint, tokens.Color.Text.Secondary, spec.HintVerbatim)] : [],
                    ],
                },
                .. right,
            ],
        };
    }

    /// <summary>A bar that is full as far as something has come.</summary>
    /// <param name="share">From 0 to 1.</param>
    /// <param name="glides">Whether it glides to a new length. It also glides after its place, so only for a bar that stays where it is.</param>
    public static UiNode ProgressBar(DesignTokens tokens, string key, string name, double share, double height = 6.0, DimensionValue? width = null, bool glides = false)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        return new UiNode
        {
            Key = key,
            Role = UiRole.Group,
            Name = name,
            Style = new UiStyle
            {
                Width = width ?? DimensionValue.Percent(100),
                Height = height,
                FlexShrink = 0.0,
                Radius = tokens.Radius.Full,
                Background = tokens.Color.Surface.Input,
                Overflow = OverflowMode.Clip,
            },
            Children =
            [
                new UiNode
                {
                    Key = "done",
                    LayoutTransition = glides,
                    Style = new UiStyle { Width = DimensionValue.Percent(Math.Clamp(share, 0.0, 1.0) * 100.0), Height = height, Radius = tokens.Radius.Full, Background = tokens.Color.Accent.Solid },
                },
            ],
        };
    }

    /// <summary>Single-choice segmented button bar.</summary>
    public static UiNode Segmented(DesignTokens tokens, SegmentedSpec spec)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);
        var items = new UiNode[spec.Options.Count];
        for (var i = 0; i < spec.Options.Count; i++)
        {
            var opt = spec.Options[i];
            var selected = string.Equals(opt.Value, spec.Value, StringComparison.Ordinal);
            var kids = new List<UiNode>(2);
            if (opt.Icon is { } ic)
                kids.Add(IconNode("icon", ic, tokens.Size.IconSm));
            kids.Add(new UiNode
            {
                Key = "label",
                Text = new UiText(opt.Label, TextStyleOf(selected ? tokens.Type.BodyStrong : tokens.Type.Body)),
            });
            items[i] = new UiNode
            {
                Key = opt.Value,
                Role = UiRole.Radio,
                Name = opt.Label,
                Tooltip = opt.Tooltip,
                States = new UiStates
                {
                    Checked = selected ? UiCheckedState.Checked : UiCheckedState.Unchecked,
                    Selected = selected,
                    Disabled = spec.Disabled ? true : null,
                },
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Gap = 4.0,
                    Height = tokens.Size.Control - 4.0,
                    Padding = Edges.Symmetric(0.0, tokens.Space[2]),
                    Radius = tokens.Radius.Xs,
                    Background = selected ? tokens.Color.Surface.Control : null,
                    Color = spec.Disabled
                        ? tokens.Color.Text.Disabled
                        : selected ? tokens.Color.Text.Primary : tokens.Color.Text.Secondary,
                },
                Variants = spec.Disabled || selected
                    ? new UiVariants()
                    : new UiVariants { Hover = new UiPaintStyle { Background = tokens.Color.State.Hover, Color = tokens.Color.Text.Primary } },
                OnClick = spec.Disabled ? null : _ => spec.OnChange(opt.Value),
                Children = kids,
            };
        }

        return new UiNode
        {
            Key = spec.Key,
            Role = UiRole.RadioGroup,
            Name = spec.Name,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexShrink = 0,
                Gap = 2.0,
                Height = tokens.Size.Control,
                Padding = 2.0,
                Radius = tokens.Radius.Sm,
                Background = tokens.Color.Surface.Input,
                Border = new UiBorder(tokens.Stroke.Hairline, tokens.Color.Border.Default),
            },
            Children = items,
        };
    }

    /// <summary>Compact capsule badge (for counts, shortcut hints, or status tags).</summary>
    public static UiNode Badge(
        DesignTokens tokens,
        string key,
        string text,
        UiColor? background = null,
        UiColor? foreground = null,
        bool verbatim = false)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        return new UiNode
        {
            Key = key,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                FlexShrink = 0,
                Padding = Edges.Symmetric(0.0, tokens.Space[1]),
                Radius = tokens.Radius.Xs,
                Background = background ?? tokens.Color.Surface.Control,
                Border = new UiBorder(tokens.Stroke.Hairline, tokens.Color.Border.Subtle),
                Color = foreground ?? tokens.Color.Text.Secondary,
            },
            Text = new UiText(text, TextStyleOf(tokens.Type.Caption), Verbatim: verbatim),
        };
    }

    /// <summary>Horizontal or vertical hairline separator.</summary>
    public static UiNode Divider(DesignTokens tokens, string key = "divider", bool vertical = false)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        return new UiNode
        {
            Key = key,
            Role = UiRole.Separator,
            Style = vertical
                ? new UiStyle
                {
                    Width = tokens.Stroke.Hairline,
                    Height = DimensionValue.Percent(100),
                    FlexShrink = 0,
                    Background = tokens.Color.Border.Subtle,
                }
                : new UiStyle
                {
                    Height = tokens.Stroke.Hairline,
                    FlexShrink = 0,
                    Background = tokens.Color.Border.Subtle,
                },
        };
    }

    /// <summary>Floating toolbar capsule drawn over viewport imagery with backdrop blur.</summary>
    public static UiNode ChromeGroup(
        DesignTokens tokens,
        string key,
        string name,
        IReadOnlyList<UiNode> children)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        return new UiNode
        {
            Key = key,
            Role = UiRole.Toolbar,
            Name = name,
            Interactive = true,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexShrink = 0,
                Height = tokens.Size.Toolbar,
                Padding = 4.0,
                Radius = tokens.Radius.Md,
                Background = tokens.Color.Viewport.Chrome,
                BackdropBlur = tokens.Blur.ViewportChrome,
                Border = new UiBorder(tokens.Stroke.Hairline, tokens.Color.Border.Default),
                Shadows = tokens.ElevationShadows(ElevationLevel.Low),
            },
            Children = children,
        };
    }

    /// <summary>24 px button placed inside a <see cref="ChromeGroup"/>.</summary>
    public static UiNode ChromeButton(DesignTokens tokens, ChromeButtonSpec spec)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);
        var hasText = spec.Label is not null;
        var color = spec.Color ?? (hasText ? tokens.Color.Text.Primary : tokens.Color.Text.Secondary);
        var look = ActionLook(tokens, spec.Tooltip, color, spec.On);
        var children = new List<UiNode>(3);
        if (spec.Icon is { } ic)
        {
            var iconStyle = hasText && spec.On != true && !look.Disabled
                ? new UiStyle { Color = tokens.Color.Text.Secondary }
                : null;
            children.Add(IconNode("icon", ic, tokens.Size.Icon, iconStyle));
        }
        // A tool that the icon font has no glyph for, drawn in a square of 16.
        if (spec.Drawing is { } drawing) children.Add(new UiNode { Key = "icon", VectorPaths = drawing, Style = new UiStyle { Width = 16.0, Height = 16.0 } });
        if (hasText)
        {
            children.Add(new UiNode
            {
                Key = "label",
                Text = new UiText(spec.Label!, TextStyleOf(tokens.Type.Body), Verbatim: spec.Verbatim),
            });
        }
        if (spec.Chevron)
        {
            children.Add(IconNode("chevron", IconName.ChevronDown, 14, new UiStyle { Color = tokens.Color.Text.Tertiary }));
        }
        return new UiNode
        {
            Key = spec.Key,
            Role = UiRole.Button,
            Name = spec.Name ?? spec.Tooltip.Title,
            States = look.States,
            Tooltip = spec.Tooltip,
            Style = look.Style with
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                FlexShrink = 0,
                Gap = 4.0,
                Height = 24.0,
                MinWidth = 28.0,
                Padding = spec.Padding ?? (hasText ? new Edges(0, 6, 0, 8) : Edges.Symmetric(0, 6)),
                Radius = tokens.Radius.Sm,
            },
            Variants = look.Variants,
            Children = children,
            OnClick = _ => spec.OnClick(),
        };
    }

    /// <summary>Inline accent action link executing Editor command <paramref name="id"/>.</summary>
    public static UiNode CommandLink(
        BuildContext ctx,
        string id,
        Action<string> run,
        string? title = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var tip = ctx.CommandTooltip(id);
        var disabled = tip.Reason is not null;
        var content = title ?? tip.Title;
        return new UiNode
        {
            Key = id,
            Role = UiRole.Button,
            Name = content,
            States = new UiStates { Disabled = disabled },
            Tooltip = tip,
            Style = new UiStyle
            {
                Padding = Edges.Symmetric(0, 2),
                Radius = t.Radius.Sm,
                Color = disabled ? t.Color.Text.Disabled : t.Color.Accent.Text,
                Cursor = "pointer",
            },
            Variants = disabled
                ? new UiVariants()
                : new UiVariants { Hover = new UiPaintStyle { Color = t.Color.Text.Primary } },
            Text = new UiText(content, TextStyleOf(t.Type.Body)),
            OnClick = _ => run(id),
        };
    }

    /// <summary>Centered quiet placeholder displayed when a panel or list has no rows.</summary>
    public static UiNode EmptyState(
        BuildContext ctx,
        string key,
        string message,
        string? detail = null,
        bool detailVerbatim = false,
        IReadOnlyList<UiNode>? actions = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var children = new List<UiNode>
        {
            new() { Key = "message", Text = new UiText(message, TextStyleOf(t.Type.Body)) },
        };
        if (detail is not null)
        {
            children.Add(new UiNode
            {
                Key = "detail",
                Text = new UiText(detail, TextStyleOf(t.Type.Body), Verbatim: detailVerbatim),
            });
        }
        if (actions is not null) children.AddRange(actions);
        return new UiNode
        {
            Key = key,
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Padding = t.Size.Pad.Panel,
                Color = t.Color.Text.Tertiary,
            },
            Children =
            [
                new UiNode
                {
                    Key = "line",
                    Style = new UiStyle
                    {
                        MinWidth = 0.0,
                        FlexShrink = 1.0,
                        FlexWrap = FlexWrap.Wrap,
                        AlignItems = AlignItems.Center,
                        JustifyContent = JustifyContent.Center,
                        Gap = new Gap(4.0, 8.0),
                    },
                    Children = children,
                },
            ],
        };
    }

    /// <summary>Search filter input box with leading magnifying-glass icon.</summary>
    public static UiNode FilterBox(BuildContext ctx, FilterBoxSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var baseStyle = new UiStyle
        {
            FlexGrow = 1.0,
            FlexShrink = 1.0,
            MinWidth = 60.0,
            Height = t.Size.Control,
            FlexDirection = FlexDirection.Row,
            AlignItems = AlignItems.Center,
            Gap = 4.0,
            Padding = new Edges(0, 8, 0, 6),
            Radius = t.Radius.Sm,
            Background = t.Color.Surface.Input,
            Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
        };
        return new UiNode
        {
            Key = "filter-box",
            Style = MergeStyle(baseStyle, spec.Style),
            Variants = new UiVariants
            {
                Hover = new UiPaintStyle { Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Strong) },
            },
            Children =
            [
                IconNode("icon", IconName.Search, t.Size.IconSm, new UiStyle { FlexShrink = 0, Color = t.Color.Text.Tertiary }),
                new UiNode
                {
                    Key = spec.Key,
                    Role = UiRole.Textbox,
                    Name = spec.Name,
                    AutoFocus = spec.AutoFocus,
                    TextInput = new UiTextInput
                    {
                        Value = spec.Value,
                        Placeholder = spec.Name,
                        Style = TextStyleOf(t.Type.Body),
                        SelectionColor = t.Color.Selection.Focused,
                        OnChange = spec.OnChange,
                        OnEscape = spec.OnEscape,
                    },
                    OnFocus = spec.OnFocus,
                    Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0, Color = t.Color.Text.Primary },
                },
            ],
        };
    }

    public static UiPaintStyle FocusRing(DesignTokens tokens, double offset = 1.0) =>
        new() { Outline = new UiOutline(tokens.Stroke.Focus, offset, tokens.Color.Focus.Ring) };

    internal static UiStyle MergeStyle(UiStyle baseStyle, UiStyle? extra)
    {
        if (extra is null) return baseStyle;
        return new UiStyle
        {
            FlexDirection = extra.FlexDirection ?? baseStyle.FlexDirection,
            Width = extra.Width ?? baseStyle.Width,
            Height = extra.Height ?? baseStyle.Height,
            MinWidth = extra.MinWidth ?? baseStyle.MinWidth,
            MaxWidth = extra.MaxWidth ?? baseStyle.MaxWidth,
            MinHeight = extra.MinHeight ?? baseStyle.MinHeight,
            MaxHeight = extra.MaxHeight ?? baseStyle.MaxHeight,
            FlexGrow = extra.FlexGrow ?? baseStyle.FlexGrow,
            FlexShrink = extra.FlexShrink ?? baseStyle.FlexShrink,
            FlexBasis = extra.FlexBasis ?? baseStyle.FlexBasis,
            JustifyContent = extra.JustifyContent ?? baseStyle.JustifyContent,
            AlignItems = extra.AlignItems ?? baseStyle.AlignItems,
            AlignSelf = extra.AlignSelf ?? baseStyle.AlignSelf,
            FlexWrap = extra.FlexWrap ?? baseStyle.FlexWrap,
            AlignContent = extra.AlignContent ?? baseStyle.AlignContent,
            Padding = extra.Padding ?? baseStyle.Padding,
            Margin = extra.Margin ?? baseStyle.Margin,
            Gap = extra.Gap ?? baseStyle.Gap,
            Position = extra.Position ?? baseStyle.Position,
            Top = extra.Top ?? baseStyle.Top,
            Right = extra.Right ?? baseStyle.Right,
            Bottom = extra.Bottom ?? baseStyle.Bottom,
            Left = extra.Left ?? baseStyle.Left,
            Overflow = extra.Overflow ?? baseStyle.Overflow,
            ScrollAxis = extra.ScrollAxis ?? baseStyle.ScrollAxis,
            Background = extra.Background ?? baseStyle.Background,
            Border = extra.Border ?? baseStyle.Border,
            Radius = extra.Radius ?? baseStyle.Radius,
            Outline = extra.Outline ?? baseStyle.Outline,
            Shadows = extra.Shadows ?? baseStyle.Shadows,
            BackdropBlur = extra.BackdropBlur ?? baseStyle.BackdropBlur,
            Opacity = extra.Opacity ?? baseStyle.Opacity,
            Color = extra.Color ?? baseStyle.Color,
            ScrollbarColor = extra.ScrollbarColor ?? baseStyle.ScrollbarColor,
            Cursor = extra.Cursor ?? baseStyle.Cursor,
        };
    }
}
