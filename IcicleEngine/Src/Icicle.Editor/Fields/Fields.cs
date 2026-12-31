using System.Globalization;
using Icicle.Core;
using Icicle.Editor.Controls;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Fields;

public enum FieldPhase
{
    Set,
    Step,
    Drag,
    End,
    Cancel,
}

/// <summary>An edit emitted by an Inspector field widget.</summary>
public sealed record FieldEdit<T>(FieldPhase Phase, Func<T, T> Apply);

/// <summary>Either a uniform value <typeparamref name="T"/> or <see cref="Mixed"/> across a multi-selection.</summary>
public readonly record struct FieldValue<T>
{
    public bool IsMixed { get; }
    public T Value { get; }

    private FieldValue(bool isMixed, T value)
    {
        IsMixed = isMixed;
        Value = value;
    }

    public static FieldValue<T> Mixed => new(true, default!);
    public static FieldValue<T> Of(T value) => new(false, value);
    public static implicit operator FieldValue<T>(T value) => Of(value);
}

public enum ColorFormat
{
    Hex,
    Oklch,
}

public sealed record FieldSpec<T>(
    string Key,
    string Label,
    FieldValue<T> Value,
    Action<FieldEdit<T>> OnEdit,
    bool HasDefault = false,
    T DefaultValue = default!,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

public sealed record NumberFieldSpec(
    string Key,
    string Label,
    FieldValue<double> Value,
    Action<FieldEdit<double>> OnEdit,
    NumberSpec? Number = null,
    double? DefaultValue = null,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

public sealed record VectorLockSpec(bool On, Action OnToggle);

public sealed record VectorFieldSpec(
    string Key,
    string Label,
    IReadOnlyList<FieldValue<double>> Values,
    Action<FieldEdit<double[]>> OnEdit,
    NumberSpec? Number = null,
    double[]? DefaultValue = null,
    string? Disabled = null,
    VectorLockSpec? Lock = null,
    IReadOnlyList<string>? Axes = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

public sealed record TextFieldSpec(
    string Key,
    string Label,
    FieldValue<string> Value,
    Action<FieldEdit<string>> OnEdit,
    string? Placeholder = null,
    string? DefaultValue = null,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

/// <param name="Verbatim">Whether <paramref name="Label"/> is a word of the Project, which has no translation.</param>
public sealed record DropdownOption(string Value, string Label, bool Verbatim = false);

public sealed record DropdownFieldSpec(
    string Key,
    string Label,
    FieldValue<string> Value,
    IReadOnlyList<DropdownOption> Options,
    Action<FieldEdit<string>> OnEdit,
    string? DefaultValue = null,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

public sealed record ColorFieldSpec(
    string Key,
    string Label,
    FieldValue<UiColor> Value,
    Action<FieldEdit<UiColor>> OnEdit,
    ColorFormat Format = ColorFormat.Hex,
    UiColor? DefaultValue = null,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

public sealed record SliderFieldSpec(
    string Key,
    string Label,
    FieldValue<double> Value,
    double Min,
    double Max,
    Action<FieldEdit<double>> OnEdit,
    NumberSpec? Number = null,
    double? DefaultValue = null,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

public sealed record AssetFieldSpec(
    string Key,
    string Label,
    FieldValue<string?> Value,
    string AssetKind,
    AssetKindLook Look,
    ShownAsset? Asset,
    Action<string> OnPick,
    Action<FieldEdit<string?>> OnEdit,
    UiImageSource? Thumbnail = null,
    Func<string, Task>? OnPaste = null,
    string? DefaultValue = null,
    bool HasDefault = false,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false,
    AssetPlay? Play = null,
    bool Required = false);

/// <summary>The button in an Asset field that plays a sound, or stops the one that plays.</summary>
public sealed record AssetPlay(bool Playing, Action OnClick);

public sealed record EntityFieldSpec(
    string Key,
    string Label,
    FieldValue<string?> Value,
    Action<string> OnPick,
    Action<FieldEdit<string?>> OnEdit,
    string? DefaultValue = null,
    bool HasDefault = false,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false,
    string? Nobody = null);

public sealed record FlagOption(string Label, long Mask, bool Verbatim = false);

/// <param name="Values">The number of each selected Entity.</param>
public sealed record FlagsFieldSpec(
    string Key,
    string Label,
    IReadOnlyList<long> Values,
    IReadOnlyList<FlagOption> Options,
    Action<FieldEdit<long>> OnEdit,
    long? DefaultValue = null,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

public readonly record struct CurvePoint(double Time, double Value);

public sealed record CurveFieldSpec(
    string Key,
    string Label,
    FieldValue<IReadOnlyList<CurvePoint>> Value,
    Action<FieldEdit<IReadOnlyList<CurvePoint>>> OnEdit,
    double Height = 48.0,
    string? Disabled = null,
    UiTooltip? LabelTooltip = null,
    bool LabelVerbatim = false);

/// <param name="Cards">Whether each field is a row of an <see cref="EditorControls.Card"/>, with the first sentence of what its tooltip says under its name.</param>
public sealed record FieldsOptions(
    Action Rebuild,
    Func<UiSurface?> Surface,
    double LabelWidth = 100.0,
    Action<string>? Reverted = null,
    bool ResizableLabels = false,
    Func<UiText, double?>? Measure = null,
    bool PadSides = false,
    bool Cards = false);

/// <summary>
/// Full suite of Inspector property field widgets (Bool/Checkbox/Toggle, Int, Float/Number, String/Text,
/// Vec2/Vec3/Vec4, Quat, Color Hex/Oklch, Enum/Dropdown, Slider, AssetRef, EntityRef, Flags, Curve),
/// managing inline expression drafts, pointer scrubs, dropdown/color popovers, and reset slots.
/// </summary>
public sealed class EditorFields
{
    private const string Dash = "—";
    // A vector keeps room for this in every component, so its row does not move at each digit that is typed or dragged.
    private const string UsualNumber = "-12.345";
    private const double VectorGap = 3.0;
    internal const double ResetSlot = 16.0;
    private const double LabelExtra = 16.0;
    private const double LabelGap = 2.0;
    private const double SplitWidth = 6.0;
    // What labels and fields have at least, however narrow the Panel is or far the line between them is dragged.
    private const double LeastLabel = 56.0;
    private const double LeastField = 96.0;
    private const double StripeWidth = 3.0;
    private const double ColorPopoverWidth = 300.0;
    private const double CardField = 160.0;
    private static readonly string[] DefaultAxes = ["X", "Y", "Z", "W"];

    private sealed class NumberEditState(string initial)
    {
        public string Initial { get; } = initial;
        public NumberExpressionError? Error { get; set; }
    }

    private sealed class ScrubState(double start, double width, double speed)
    {
        public double Start { get; } = start;
        public double Width { get; } = width;
        public double Speed { get; set; } = speed;
        public bool Active { get; set; }
        public double Delta { get; set; }
    }

    /// <summary>
    /// The open color popover. It is one gesture from opening to closing, whatever its sliders and their number boxes
    /// call theirs, and it keeps the channels itself: black and white cannot give back the hue and chroma they had.
    /// </summary>
    private sealed class ColorPick(string key, string node, UiColor before, Oklch start)
    {
        public string Key { get; } = key;
        public string Node { get; } = node;
        public UiColor Before { get; } = before;
        public double[] Channels { get; } = [start.L, start.C, start.H, start.A];
        public UiColor? Chosen { get; set; }
        /// <summary>The channel that is dragged and the choice, as they were when the drag began.</summary>
        public (double Channel, UiColor? Chosen)? Held { get; set; }
        public required Action<FieldEdit<UiColor>> OnEdit { get; set; }
    }

    private readonly FieldsOptions _options;
    private readonly Dictionary<string, NumberEditState> _editing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScrubState> _scrubs = new(StringComparer.Ordinal);
    private string? _badColor;
    private double? _labelWidth;
    // How far in the rows that are built now begin, and the room that those built so far would like.
    private double _indent;
    private double _widestLabel;
    private double _widestField;
    private bool _splitHot;
    private (double Edge, double Most, double? Before)? _splitDrag;
    // The field whose list is open, and the node it hangs from.
    private (string Key, string Node)? _openDropdown;
    private ColorPick? _pick;

    public EditorFields(FieldsOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>How wide the user has made the labels, or null for as wide as they need; only with <see cref="FieldsOptions.ResizableLabels"/>.</summary>
    public double? LabelWidth
    {
        get => _labelWidth;
        set => _labelWidth = value is { } width && double.IsFinite(width) ? Math.Max(LeastLabel, width) : null;
    }

    /// <summary>Called once the user has chosen another <see cref="LabelWidth"/>.</summary>
    public Action? LabelWidthChosen { get; set; }

    /// <summary>
    /// Builds what shows rows in one Panel, all with their fields in one column. The labels have the width that the widest of
    /// them needs, or that the user gave them, as far as the numbers of vectors keep their line. A label with less room is cut.
    /// </summary>
    public UiNode Aligned(Func<UiNode> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        (_widestLabel, _widestField) = (LeastLabel, LeastField);
        var node = build();
        return InColumns(node, (_labelWidth ?? _widestLabel) - StartWidth, _widestField);
    }

    private double StartWidth => _labelWidth ?? _options.LabelWidth;

    private static UiNode InColumns(UiNode node, double wider, double field)
    {
        if (node.Children is not { Count: > 0 } children) return node;
        if (children is [{ Key: "label", Style.Width: { } own } first, { Key: "split" } split, { Key: "control" } control])
        {
            return node with
            {
                Children =
                [
                    first with { Style = first.Style with { Width = own.Value + wider } },
                    split,
                    control with { Style = control.Style! with { FlexBasis = field } },
                ],
            };
        }
        UiNode[]? placed = null;
        for (var i = 0; i < children.Count; i++)
        {
            var child = InColumns(children[i], wider, field);
            if (ReferenceEquals(child, children[i])) continue;
            placed ??= [.. children];
            placed[i] = child;
        }
        return placed is null ? node : node with { Children = placed };
    }

    /// <summary>Builds rows that begin further in, so that their fields still start where those of the rows around them do.</summary>
    public T Nested<T>(double indent, Func<T> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        _indent += indent;
        try
        {
            return rows();
        }
        finally
        {
            _indent -= indent;
        }
    }

    public UiNode Text(BuildContext ctx, TextFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var disabled = spec.Disabled is not null;
        var modified = !spec.Value.IsMixed && spec.DefaultValue is not null &&
            !string.Equals(spec.Value.Value, spec.DefaultValue, StringComparison.Ordinal);
        var box = new UiNode
        {
            Key = "input",
            Role = UiRole.Textbox,
            Name = spec.Label,
            Tooltip = disabled ? new UiTooltip(spec.Label, Reason: spec.Disabled) : null,
            States = disabled ? new UiStates { Disabled = true } : null,
            TextInput = disabled ? null : new UiTextInput
            {
                Value = spec.Value.IsMixed ? string.Empty : spec.Value.Value,
                Placeholder = spec.Value.IsMixed ? Dash : spec.Placeholder,
                Style = EditorControls.TextStyleOf(t.Type.Body),
                SelectionColor = t.Color.Selection.Focused,
                OnCommit = text =>
                {
                    spec.OnEdit(new FieldEdit<string>(FieldPhase.Set, _ => text));
                    return true;
                },
            },
            Style = InputBoxStyle(t, disabled, error: false) with
            {
                FlexGrow = 1,
                MinWidth = 0,
                Padding = Edges.Symmetric(0, 6),
                Color = disabled ? t.Color.Text.Disabled : t.Color.Text.Primary,
            },
            Variants = disabled ? new UiVariants() : InputVariants(t, error: false),
            Children = !disabled ? null :
            [
                new UiNode
                {
                    Key = "value",
                    Style = new UiStyle { MinWidth = 0 },
                    Text = new UiText(spec.Value.IsMixed ? Dash : spec.Value.Value, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true, MaxLines: 1),
                },
            ],
        };
        return FieldRow(ctx, spec.Key, spec.Label, box, modified && !disabled,
            spec.DefaultValue is not null ? () => spec.OnEdit(new FieldEdit<string>(FieldPhase.Set, _ => spec.DefaultValue)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    public UiNode Int(BuildContext ctx, NumberFieldSpec spec) =>
        Number(ctx, spec with { Number = (spec.Number ?? NumberSpec.Default) with { Integer = true } });

    public UiNode Float(BuildContext ctx, NumberFieldSpec spec) => Number(ctx, spec);

    public UiNode Number(BuildContext ctx, NumberFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var nspec = spec.Number ?? NumberSpec.Default;
        var disabled = spec.Disabled is not null;
        var modified = !spec.Value.IsMixed && spec.DefaultValue.HasValue &&
            Math.Abs(spec.Value.Value - spec.DefaultValue.Value) > 1e-6;
        var control = BuildNumberCell(ctx, spec.Key, spec.Label, spec.Value, nspec, disabled, spec.Disabled, axisColor: null, spec.OnEdit);
        return FieldRow(ctx, spec.Key, spec.Label, control, modified && !disabled,
            spec.DefaultValue is { } d ? () => spec.OnEdit(new FieldEdit<double>(FieldPhase.Set, _ => d)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    public UiNode Vec2(BuildContext ctx, VectorFieldSpec spec) => Vector(ctx, spec);
    public UiNode Vec3(BuildContext ctx, VectorFieldSpec spec) => Vector(ctx, spec);
    public UiNode Vec4(BuildContext ctx, VectorFieldSpec spec) => Vector(ctx, spec);

    public UiNode Vector(BuildContext ctx, VectorFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var nspec = spec.Number ?? NumberSpec.Default;
        var disabled = spec.Disabled is not null;
        var count = spec.Values.Count;
        var axes = spec.Axes ?? DefaultAxes;
        UiColor AxisColor(int i) => i switch
        {
            0 => t.Color.Axis.X,
            1 => t.Color.Axis.Y,
            2 => t.Color.Axis.Z,
            _ => t.Color.Text.Tertiary,
        };

        var cells = new UiNode[count];
        var modified = false;
        for (var i = 0; i < count; i++)
        {
            var idx = i;
            var val = spec.Values[i];
            if (!val.IsMixed && spec.DefaultValue is { } def && i < def.Length && Math.Abs(val.Value - def[i]) > 1e-6)
                modified = true;
            var axName = i < axes.Count ? axes[i] : string.Create(CultureInfo.InvariantCulture, $"{i}");
            cells[i] = BuildNumberCell(
                ctx,
                $"{spec.Key}.{idx}",
                $"{spec.Label} {axName}",
                val,
                nspec,
                disabled,
                spec.Disabled,
                AxisColor(i),
                compEdit =>
                {
                    var locked = spec.Lock?.On == true;
                    spec.OnEdit(new FieldEdit<double[]>(compEdit.Phase, start =>
                    {
                        var copy = (double[])start.Clone();
                        if (idx >= copy.Length) return copy;
                        var prev = copy[idx];
                        var nextVal = compEdit.Apply(prev);
                        copy[idx] = nextVal;
                        if (locked && Math.Abs(prev) > 1e-9)
                        {
                            var ratio = nextVal / prev;
                            for (var j = 0; j < copy.Length; j++)
                            {
                                if (j != idx) copy[j] = NumberFieldMath.TypedValue(nspec, copy[j] * ratio);
                            }
                        }
                        return copy;
                    }));
                });
        }

        UiNode? labelExtra = spec.Lock is { } lk
            ? EditorControls.IconButton(t, new IconButtonSpec(
                Key: "lock",
                Icon: lk.On ? IconName.Link : IconName.Unlink,
                Tooltip: new UiTooltip(ctx.Messages.Get(I18nKeys.FieldsLockProportions)),
                On: lk.On,
                Size: LabelExtra,
                Glyph: t.Size.IconXs,
                OnClick: _ => lk.OnToggle()))
            : null;

        double WidthOf(string number) => MeasureText(new UiText(number, EditorControls.TextStyleOf(t.Type.Body, ["tnum"]), Verbatim: true));
        double CellOf(double number) => Math.Ceiling(number) + StripeWidth + AxisPadding.Left + AxisPadding.Right;
        var usual = WidthOf(UsualNumber);
        var cellWidth = CellOf(spec.Values.Select(v => WidthOf(Shown(v, nspec, axis: true))).Append(usual).Max());
        // Four numbers are two and two. Longer numbers than usual take another line rather than room from the labels.
        double RowOf(double cell) => (count == 4 && _options.ResizableLabels ? 2 : count) * (cell + VectorGap) - VectorGap;
        var labelTooltip = nspec.Unit is { } unit && !IsSuffix(unit) && spec.LabelTooltip is { } tip
            ? tip with { Data = [.. tip.Data ?? [], unit] }
            : spec.LabelTooltip;
        var rowControl = new UiNode
        {
            Key = "vec",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, FlexWrap = FlexWrap.Wrap, FlexGrow = 1, FlexBasis = 0, MinWidth = 0, Gap = VectorGap },
            // Four numbers wrap as two and two.
            Children = count == 4 ? [Pair(0), Pair(2)] : cells.Select(Sized).ToArray(),
        };
        UiNode Sized(UiNode cell) => cell with { Style = cell.Style! with { FlexBasis = cellWidth } };
        UiNode Pair(int first) => new()
        {
            Key = $"pair{first}",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, FlexGrow = 1, FlexBasis = 2.0 * cellWidth + VectorGap, MinWidth = 0, Gap = VectorGap },
            Children = [Sized(cells[first]), Sized(cells[first + 1])],
        };
        return FieldRow(ctx, spec.Key, spec.Label, rowControl, modified && !disabled,
            spec.DefaultValue is { } d ? () => spec.OnEdit(new FieldEdit<double[]>(FieldPhase.Set, _ => (double[])d.Clone())) : null,
            spec.Disabled, labelExtra, labelTooltip, spec.LabelVerbatim,
            controlWidth: RowOf(_options.ResizableLabels ? CellOf(usual) : cellWidth));
    }

    /// <summary>Edits a unit quaternion <c>[x, y, z, w]</c> via XYZ Euler angles in degrees.</summary>
    public UiNode Quat(
        BuildContext ctx,
        string key,
        string label,
        FieldValue<double[]> value,
        Action<FieldEdit<double[]>> onEdit,
        double[]? defaultValue = null,
        string? disabled = null,
        UiTooltip? labelTooltip = null,
        bool labelVerbatim = false)
    {
        FieldValue<double>[] eulerVals;
        if (value.IsMixed || value.Value.Length < 4)
        {
            eulerVals = [FieldValue<double>.Mixed, FieldValue<double>.Mixed, FieldValue<double>.Mixed];
        }
        else
        {
            var e = QuatToEulerDeg(value.Value);
            eulerVals = [e[0], e[1], e[2]];
        }
        var defEuler = defaultValue is { Length: >= 4 } ? QuatToEulerDeg(defaultValue) : [0.0, 0.0, 0.0];
        return Vector(ctx, new VectorFieldSpec(
            Key: key,
            Label: label,
            Values: eulerVals,
            OnEdit: edit => onEdit(new FieldEdit<double[]>(edit.Phase, q =>
            {
                var startEuler = q.Length >= 4 ? QuatToEulerDeg(q) : [0.0, 0.0, 0.0];
                return EulerDegToQuat(edit.Apply(startEuler));
            })),
            Number: new NumberSpec(Unit: "°"),
            DefaultValue: defEuler,
            Disabled: disabled,
            LabelTooltip: labelTooltip,
            LabelVerbatim: labelVerbatim));
    }

    public UiNode Checkbox(BuildContext ctx, FieldSpec<bool> spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var disabled = spec.Disabled is not null;
        var checkedState = spec.Value.IsMixed
            ? UiCheckedState.Mixed
            : spec.Value.Value ? UiCheckedState.Checked : UiCheckedState.Unchecked;
        var modified = spec.HasDefault && !spec.Value.IsMixed && spec.Value.Value != spec.DefaultValue;

        var box = new UiNode
        {
            Key = "check",
            Role = UiRole.Checkbox,
            Name = spec.Label,
            Tooltip = disabled ? new UiTooltip(spec.Label, Reason: spec.Disabled) : null,
            States = new UiStates { Checked = checkedState, Disabled = disabled ? true : null },
            Style = new UiStyle
            {
                Width = t.Size.Checkbox,
                Height = t.Size.Checkbox,
                FlexShrink = 0,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Radius = t.Radius.Xs,
                Background = checkedState != UiCheckedState.Unchecked
                    ? (disabled ? t.Color.Surface.Control : t.Color.Accent.Solid)
                    : t.Color.Surface.Input,
                Border = checkedState == UiCheckedState.Unchecked
                    ? new UiBorder(t.Stroke.Hairline, t.Color.Border.Default)
                    : null,
            },
            Variants = disabled ? new UiVariants() : new UiVariants { FocusVisible = EditorControls.FocusRing(t) },
            OnClick = disabled ? null : _ =>
            {
                var next = spec.Value.IsMixed || !spec.Value.Value;
                spec.OnEdit(new FieldEdit<bool>(FieldPhase.Set, _ => next));
            },
            Children = checkedState switch
            {
                UiCheckedState.Checked => [EditorControls.IconNode("glyph", IconName.Check, t.Size.IconXs, new UiStyle { Color = disabled ? t.Color.Text.Disabled : t.Color.Text.OnAccent })],
                UiCheckedState.Mixed => [new UiNode { Key = "mixed", Style = new UiStyle { Width = 8, Height = 2, Background = t.Color.Text.OnAccent } }],
                _ => [],
            },
        };
        return FieldRow(ctx, spec.Key, spec.Label, box, modified && !disabled,
            spec.HasDefault ? () => spec.OnEdit(new FieldEdit<bool>(FieldPhase.Set, _ => spec.DefaultValue)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    public UiNode Toggle(BuildContext ctx, FieldSpec<bool> spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var disabled = spec.Disabled is not null;
        var isOn = !spec.Value.IsMixed && spec.Value.Value;
        var modified = spec.HasDefault && !spec.Value.IsMixed && spec.Value.Value != spec.DefaultValue;
        var sw = EditorControls.Switch(ctx.Tokens, new ToggleSpec(
            "switch", spec.Label, isOn,
            next => spec.OnEdit(new FieldEdit<bool>(FieldPhase.Set, _ => next)),
            disabled,
            disabled ? new UiTooltip(spec.Label, Reason: spec.Disabled) : null));
        return FieldRow(ctx, spec.Key, spec.Label, sw, modified && !disabled,
            spec.HasDefault ? () => spec.OnEdit(new FieldEdit<bool>(FieldPhase.Set, _ => spec.DefaultValue)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim, cardWidth: null);
    }

    public UiNode Dropdown(BuildContext ctx, DropdownFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var disabled = spec.Disabled is not null;
        var chosen = spec.Value.IsMixed ? null : spec.Options.FirstOrDefault(o => string.Equals(o.Value, spec.Value.Value, StringComparison.Ordinal));
        var shown = spec.Value.IsMixed ? Dash : chosen?.Label ?? spec.Value.Value;
        var modified = !spec.Value.IsMixed && spec.DefaultValue is not null &&
            !string.Equals(spec.Value.Value, spec.DefaultValue, StringComparison.Ordinal);
        var field = OpensList(ctx, spec.Key, spec.Label, new UiText(shown, EditorControls.TextStyleOf(t.Type.Body), Verbatim: chosen?.Verbatim == true), spec.Value.IsMixed, spec.Disabled, () =>
        {
            var optNodes = new UiNode[spec.Options.Count];
            for (var i = 0; i < spec.Options.Count; i++)
            {
                var opt = spec.Options[i];
                var selected = !spec.Value.IsMixed && string.Equals(opt.Value, spec.Value.Value, StringComparison.Ordinal);
                optNodes[i] = ListLine(t, opt.Value, opt.Label, new UiStates { Selected = selected, Checked = selected ? UiCheckedState.Checked : null }, () =>
                {
                    _openDropdown = null;
                    spec.OnEdit(new FieldEdit<string>(FieldPhase.Set, _ => opt.Value));
                    _options.Rebuild();
                }) with { Text = new UiText(opt.Label, EditorControls.TextStyleOf(t.Type.Body), Verbatim: opt.Verbatim) };
            }
            return optNodes;
        });
        return FieldRow(ctx, spec.Key, spec.Label, field, modified && !disabled,
            spec.DefaultValue is not null ? () => spec.OnEdit(new FieldEdit<string>(FieldPhase.Set, _ => spec.DefaultValue)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    /// <summary>A line of the list of a field.</summary>
    private static UiNode ListLine(DesignTokens t, string key, string name, UiStates states, Action onClick) => new()
    {
        Key = key,
        Role = UiRole.MenuItem,
        Name = name,
        States = states,
        Style = new UiStyle
        {
            Height = t.Size.Row,
            Padding = Edges.Symmetric(0, t.Space[2]),
            AlignItems = AlignItems.Center,
            FlexDirection = FlexDirection.Row,
            Radius = t.Radius.Sm,
            Background = states.Selected == true ? t.Color.State.Press : null,
            Color = t.Color.Text.Primary,
        },
        Variants = EditorControls.RowHover(t),
        OnClick = _ => onClick(),
    };

    /// <summary>What a field shows that opens a list below itself.</summary>
    private UiNode OpensList(BuildContext ctx, string key, string label, UiText shown, bool faint, string? disabledReason, Func<IReadOnlyList<UiNode>> lines)
    {
        var t = ctx.Tokens;
        var disabled = disabledReason is not null;
        var isOpen = string.Equals(_openDropdown?.Key, key, StringComparison.Ordinal);
        var children = new List<UiNode>(3)
        {
            new()
            {
                Key = "value",
                Text = shown,
                Style = new UiStyle
                {
                    FlexGrow = 1,
                    MinWidth = 0,
                    Color = disabled ? t.Color.Text.Disabled : faint ? t.Color.Text.Tertiary : t.Color.Text.Primary,
                },
            },
            EditorControls.IconNode("chevron", IconName.ChevronDown, t.Size.IconSm, new UiStyle { Color = t.Color.Text.Tertiary }),
        };

        if (isOpen && !disabled)
        {
            children.Add(Overlays.Popover(t, new PopoverSpec(
                Key: "menu",
                Anchor: _openDropdown!.Value.Node,
                OnClose: _ =>
                {
                    _openDropdown = null;
                    _options.Rebuild();
                },
                Children: lines())));
        }

        return new UiNode
        {
            Key = "select",
            Role = UiRole.Button,
            Name = label,
            Tooltip = disabled ? new UiTooltip(label, Reason: disabledReason) : null,
            States = new UiStates { Expanded = isOpen, Disabled = disabled ? true : null },
            Style = InputBoxStyle(t, disabled, error: false) with
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexGrow = 1,
                MinWidth = 0,
                Padding = new Edges(0, 6, 0, 8),
                Gap = 4.0,
            },
            Variants = disabled ? new UiVariants() : InputVariants(t, error: false),
            OnClick = disabled ? null : e =>
            {
                _openDropdown = isOpen ? null : (key, e.NodeId);
                _options.Rebuild();
            },
            Children = children,
        };
    }

    public UiNode Slider(BuildContext ctx, SliderFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var disabled = spec.Disabled is not null;
        var nspec = (spec.Number ?? NumberSpec.Default) with { Min = spec.Min, Max = spec.Max, SoftMin = spec.Min, SoftMax = spec.Max };
        var span = Math.Max(1e-9, spec.Max - spec.Min);
        var frac = spec.Value.IsMixed ? 0.0 : Math.Clamp((spec.Value.Value - spec.Min) / span, 0.0, 1.0);
        var modified = !spec.Value.IsMixed && spec.DefaultValue.HasValue &&
            Math.Abs(spec.Value.Value - spec.DefaultValue.Value) > 1e-6;

        double ValueAt(string nodeId, double x)
        {
            var box = _options.Surface()?.Tree.FindLayout(nodeId);
            var w = box is { Width: > 0 } ? box.Width : 120.0;
            var left = box?.X ?? 0.0;
            var ratio = Math.Clamp((x - left) / w, 0.0, 1.0);
            return NumberFieldMath.TypedValue(nspec, spec.Min + ratio * span);
        }

        var track = new UiNode
        {
            Key = "track",
            Role = UiRole.Slider,
            Name = spec.Label,
            States = disabled ? new UiStates { Disabled = true } : null,
            Style = new UiStyle
            {
                FlexGrow = 1,
                MinWidth = 40,
                Height = t.Size.Control,
                FlexDirection = FlexDirection.Column,
                JustifyContent = JustifyContent.Center,
                Position = PositionMode.Relative,
                Cursor = disabled ? "default" : "ew-resize",
            },
            OnPointerDown = disabled ? null : e =>
            {
                if (e.Button != 0) return;
                e.Capture();
                var v = ValueAt(e.NodeId, e.X);
                spec.OnEdit(new FieldEdit<double>(FieldPhase.Drag, _ => v));
            },
            OnDrag = disabled ? null : e =>
            {
                var v = ValueAt(e.NodeId, e.X);
                spec.OnEdit(new FieldEdit<double>(FieldPhase.Drag, _ => v));
            },
            OnPointerUp = disabled ? null : e =>
            {
                var v = ValueAt(e.NodeId, e.X);
                spec.OnEdit(new FieldEdit<double>(FieldPhase.End, _ => v));
            },
            OnPointerCancel = disabled ? null : () => spec.OnEdit(new FieldEdit<double>(FieldPhase.Cancel, static s => s)),
            Children =
            [
                new UiNode
                {
                    Key = "rail",
                    Style = new UiStyle
                    {
                        Height = 4,
                        Radius = 2,
                        Background = t.Color.Surface.Input,
                        Overflow = OverflowMode.Clip,
                    },
                    Children = spec.Value.IsMixed
                        ? []
                        :
                        [
                            new UiNode
                            {
                                Key = "fill",
                                Style = new UiStyle
                                {
                                    Width = DimensionValue.Percent(frac * 100.0),
                                    Height = DimensionValue.Percent(100),
                                    Background = disabled ? t.Color.Text.Disabled : t.Color.Accent.Solid,
                                },
                            },
                        ],
                },
            ],
        };

        var numCell = BuildNumberCell(ctx, $"{spec.Key}.num", spec.Label, spec.Value, nspec, disabled, spec.Disabled, null, spec.OnEdit) with
        {
            Style = new UiStyle { Width = 56, FlexShrink = 0 },
        };
        var rowControl = new UiNode
        {
            Key = "slider",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, FlexGrow = 1, MinWidth = 0, Gap = 6.0 },
            Children = [track, numCell],
        };
        return FieldRow(ctx, spec.Key, spec.Label, rowControl, modified && !disabled,
            spec.DefaultValue is { } d ? () => spec.OnEdit(new FieldEdit<double>(FieldPhase.Set, _ => d)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    public UiNode Color(BuildContext ctx, ColorFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var disabled = spec.Disabled is not null;
        var formatted = spec.Value.IsMixed
            ? string.Empty
            : spec.Format == ColorFormat.Oklch
                ? ColorMath.OklchText(spec.Value.Value)
                : ColorMath.ColorText(spec.Value.Value);
        var modified = !spec.Value.IsMixed && spec.DefaultValue is { } def &&
            !string.Equals(ColorMath.ColorText(spec.Value.Value), ColorMath.ColorText(def), StringComparison.Ordinal);
        var pick = string.Equals(_pick?.Key, spec.Key, StringComparison.Ordinal) ? _pick : null;
        var isBad = string.Equals(_badColor, spec.Key, StringComparison.Ordinal);

        var kids = new List<UiNode>(3)
        {
            new()
            {
                Key = "swatch",
                Role = UiRole.Button,
                Name = spec.Label,
                States = disabled ? new UiStates { Disabled = true } : null,
                Style = new UiStyle
                {
                    Width = t.Size.Control - 4,
                    Height = t.Size.Control - 4,
                    FlexShrink = 0,
                    Radius = t.Radius.Xs,
                    Background = spec.Value.IsMixed ? t.Color.Surface.Control : spec.Value.Value,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Strong),
                },
                OnClick = disabled ? null : e =>
                {
                    CloseColor(revert: false);
                    var current = spec.Value.IsMixed ? UiColor.White : spec.Value.Value;
                    if (pick is null) _pick = new ColorPick(spec.Key, e.NodeId, current, ColorMath.ToOklch(current)) { OnEdit = spec.OnEdit };
                    _options.Rebuild();
                },
            },
            new()
            {
                Key = "text",
                Role = UiRole.Textbox,
                Name = spec.Label,
                States = disabled ? new UiStates { Disabled = true } : null,
                TextInput = disabled ? null : new UiTextInput
                {
                    Value = formatted,
                    Placeholder = spec.Value.IsMixed ? Dash : (spec.Format == ColorFormat.Oklch ? "oklch(0.7 0.14 235)" : "#rrggbbaa"),
                    Style = EditorControls.TextStyleOf(t.Type.Mono),
                    SelectionColor = t.Color.Selection.Focused,
                    OnChange = text =>
                    {
                        var bad = !string.Equals(text, formatted, StringComparison.Ordinal) && ColorMath.ParseColor(text) is null;
                        if (bad == isBad) return;
                        _badColor = bad ? spec.Key : null;
                        _options.Rebuild();
                    },
                    OnCommit = text =>
                    {
                        if (ColorMath.ParseColor(text) is not { } c) return false;
                        spec.OnEdit(new FieldEdit<UiColor>(FieldPhase.Set, _ => c));
                        return true;
                    },
                    OnReverted = () => _options.Reverted?.Invoke(spec.Label),
                },
                Style = InputBoxStyle(t, disabled, error: isBad) with
                {
                    FlexGrow = 1,
                    MinWidth = 0,
                    Padding = Edges.Symmetric(0, 6),
                    Color = disabled ? t.Color.Text.Disabled : t.Color.Text.Primary,
                },
            },
        };

        if (pick is not null && !disabled)
        {
            pick.OnEdit = spec.OnEdit;
            UiNode Channel(int i, string key, string label, double max) =>
                Slider(ctx, new SliderFieldSpec($"{spec.Key}.{key}", label, pick.Channels[i], 0, max, e => Choose(pick, i, e)));
            var picker = Overlays.Popover(t, new PopoverSpec(
                Key: "picker",
                Anchor: pick.Node,
                OnClose: CloseColor,
                Children: [Channel(0, "l", "L", 1), Channel(1, "c", "C", 0.4), Channel(2, "h", "H", 360), Channel(3, "a", "A", 1)]));
            kids.Add(picker with { Style = picker.Style! with { Width = ColorPopoverWidth } });
        }

        var control = new UiNode
        {
            Key = "color",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, FlexGrow = 1, MinWidth = 0, Gap = 6.0 },
            Children = kids,
        };
        return FieldRow(ctx, spec.Key, spec.Label, control, modified && !disabled,
            spec.DefaultValue is { } d ? () => spec.OnEdit(new FieldEdit<UiColor>(FieldPhase.Set, _ => d)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    private void Choose(ColorPick pick, int channel, FieldEdit<double> e)
    {
        // A slider that is held while the popover closes is let go of afterwards.
        if (!ReferenceEquals(_pick, pick)) return;
        var from = pick.Held ?? (pick.Channels[channel], pick.Chosen);
        pick.Held = e.Phase == FieldPhase.Drag ? from : null;
        pick.Channels[channel] = e.Apply(from.Channel);
        pick.Chosen = e.Phase == FieldPhase.Cancel
            ? from.Chosen
            : ColorMath.FromOklch(pick.Channels[0], pick.Channels[1], pick.Channels[2], pick.Channels[3]);
        var next = pick.Chosen ?? pick.Before;
        pick.OnEdit(new FieldEdit<UiColor>(pick.Chosen is null ? FieldPhase.Cancel : FieldPhase.Drag, _ => next));
        _options.Rebuild();
    }

    private void CloseColor(bool revert)
    {
        if (_pick is not { } pick) return;
        // A number being typed is part of the choice.
        if (!revert) _options.Surface()?.EndText();
        _pick = null;
        if (pick.Chosen is { } chosen)
            pick.OnEdit(new FieldEdit<UiColor>(revert ? FieldPhase.Cancel : FieldPhase.End, _ => revert ? pick.Before : chosen));
        _options.Rebuild();
    }

    /// <summary>
    /// Ends what is under way in the fields of <paramref name="panel"/> as leaving them does, for a Panel that goes on
    /// to show something else: to be called while the fields still stand for what is edited.
    /// </summary>
    public void EndEdit(string panel)
    {
        _options.Surface()?.EndText(panel);
        EndChoice();
    }

    /// <summary>
    /// Closes the color popover and keeps what was chosen in it. To be called before the gestures of the fields are
    /// cancelled: a choice is made when its slider is let go of, though its gesture lasts until the popover closes.
    /// </summary>
    public void EndChoice() => CloseColor(revert: false);

    public UiNode Asset(BuildContext ctx, AssetFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var disabled = spec.Disabled is not null;
        var modified = spec.HasDefault && !spec.Value.IsMixed &&
            !string.Equals(spec.Value.Value, spec.DefaultValue, StringComparison.Ordinal);
        var labelText = spec.Value.IsMixed
            ? Dash
            : spec.Asset?.Nameless?.Invoke(ctx.Messages) ?? spec.Asset?.Name ?? ctx.Messages.Get(I18nKeys.InspectorNone);
        var missing = spec.Asset?.Missing == true;

        var kids = new List<UiNode>(4)
        {
            Stripe("stripe", missing ? t.Color.Status.Danger : spec.Look.Color),
        };
        if (spec.Thumbnail is not null)
        {
            kids.Add(new UiNode
            {
                Key = "thumb",
                Image = new UiImage(spec.Thumbnail),
                Style = new UiStyle { Width = 16, Height = 16, FlexShrink = 0, Radius = t.Radius.Xs },
            });
        }
        else
        {
            kids.Add(EditorControls.IconNode("icon", missing ? IconName.Missing : spec.Look.Icon, t.Size.IconSm,
                new UiStyle { FlexShrink = 0, Color = missing ? t.Color.Status.Danger : t.Color.Text.Secondary }));
        }
        kids.Add(new UiNode
        {
            Key = "name",
            Text = new UiText(labelText, EditorControls.TextStyleOf(t.Type.Body), Verbatim: spec.Asset is not null),
            Style = new UiStyle
            {
                FlexGrow = 1,
                MinWidth = 0,
                Color = disabled ? t.Color.Text.Disabled
                    : missing ? t.Color.Status.Danger
                    : spec.Asset is null ? t.Color.Text.Tertiary
                    : t.Color.Text.Primary,
            },
        });
        if (!missing && spec.Play is { } play)
        {
            kids.Add(EditorControls.IconButton(t, new IconButtonSpec(
                play.Playing ? "stop" : "play", play.Playing ? IconName.Stop : IconName.Play,
                new UiTooltip(ctx.Messages.Get(play.Playing ? I18nKeys.InspectorStopSound : I18nKeys.InspectorPlaySound)),
                Size: 16, Glyph: t.Size.IconXs,
                OnClick: e =>
                {
                    e.Stop();
                    play.OnClick();
                })));
        }
        if (!disabled && !spec.Required && !spec.Value.IsMixed && spec.Value.Value is not null)
        {
            kids.Add(EditorControls.IconButton(t, new IconButtonSpec(
                "clear", IconName.Close, new UiTooltip(ctx.Messages.Get(I18nKeys.FieldsResetToDefault)),
                Size: 16, Glyph: t.Size.IconXs,
                OnClick: e =>
                {
                    e.Stop();
                    spec.OnEdit(new FieldEdit<string?>(FieldPhase.Set, _ => null));
                })));
        }

        var btn = new UiNode
        {
            Key = "asset",
            Role = UiRole.Button,
            Name = spec.Label,
            Tooltip = disabled ? new UiTooltip(spec.Label, Reason: spec.Disabled)
                : spec.Asset?.Nameless is not null ? new UiTooltip(labelText, Data: [spec.Value.Value!])
                : null,
            States = disabled ? new UiStates { Disabled = true } : null,
            Style = InputBoxStyle(t, disabled, error: missing) with
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexGrow = 1,
                MinWidth = 0,
                Overflow = OverflowMode.Clip,
                Gap = 6.0,
                Padding = new Edges(0, 4, 0, 0),
            },
            Variants = disabled ? new UiVariants() : InputVariants(t, error: missing) with
            {
                DropTarget = new UiPaintStyle { Border = new UiBorder(t.Stroke.Focus, t.Color.Accent.Base) },
            },
            Drop = disabled ? null : new UiDrop(
                Accept: (payload, _) =>
                {
                    var assets = DragPayloads.AssetsOf(payload);
                    if (assets is null) return null;
                    for (var i = 0; i < assets.Kinds.Length; i++)
                    {
                        if (string.Equals(assets.Kinds[i], spec.AssetKind, StringComparison.Ordinal))
                            return UiDropEffect.Link;
                    }
                    return null;
                },
                OnDrop: (payload, _, _) =>
                {
                    var assets = DragPayloads.AssetsOf(payload);
                    if (assets is null) return;
                    for (var i = 0; i < assets.Kinds.Length; i++)
                    {
                        if (string.Equals(assets.Kinds[i], spec.AssetKind, StringComparison.Ordinal))
                        {
                            var chosen = $"{spec.AssetKind}:{assets.Paths[i]}";
                            spec.OnEdit(new FieldEdit<string?>(FieldPhase.Set, _ => chosen));
                            return;
                        }
                    }
                }),
            OnClick = disabled ? null : e => spec.OnPick(e.NodeId),
            OnKeyDown = disabled || spec.OnPaste is not { } paste ? null : e =>
            {
                if (e.Chord != "Ctrl+V" || _options.Surface() is not { } surface) return;
                e.Stop();
                async Task PasteAsync() => await paste(await surface.PasteAsync());
                EditorAsync.Track(PasteAsync(), "fields.paste_asset");
            },
            Children = kids,
        };
        return FieldRow(ctx, spec.Key, spec.Label, btn, modified && !disabled,
            spec.HasDefault ? () => spec.OnEdit(new FieldEdit<string?>(FieldPhase.Set, _ => spec.DefaultValue)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    public UiNode EntityRef(BuildContext ctx, EntityFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var disabled = spec.Disabled is not null;
        var modified = spec.HasDefault && !spec.Value.IsMixed &&
            !string.Equals(spec.Value.Value, spec.DefaultValue, StringComparison.Ordinal);
        var hasVal = !spec.Value.IsMixed && !string.IsNullOrEmpty(spec.Value.Value);
        var text = spec.Value.IsMixed ? Dash : hasVal ? spec.Value.Value! : spec.Nobody ?? ctx.Messages.Get(I18nKeys.InspectorNone);

        var btn = new UiNode
        {
            Key = "entity",
            Role = UiRole.Button,
            Name = spec.Label,
            States = disabled ? new UiStates { Disabled = true } : null,
            Style = InputBoxStyle(t, disabled, error: false) with
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexGrow = 1,
                MinWidth = 0,
                Gap = 6.0,
                Padding = Edges.Symmetric(0, 6),
            },
            Variants = disabled ? new UiVariants() : InputVariants(t, error: false) with
            {
                DropTarget = new UiPaintStyle { Border = new UiBorder(t.Stroke.Focus, t.Color.Accent.Base) },
            },
            Drop = disabled ? null : new UiDrop(
                Accept: (payload, _) => DragPayloads.EntitiesOf(payload)?.SceneIds.Length > 0 ? UiDropEffect.Link : null,
                OnDrop: (payload, _, _) =>
                {
                    var entities = DragPayloads.EntitiesOf(payload);
                    if (entities is { SceneIds.Length: > 0 })
                    {
                        var first = entities.SceneIds[0];
                        spec.OnEdit(new FieldEdit<string?>(FieldPhase.Set, _ => first));
                    }
                }),
            OnClick = disabled ? null : e => spec.OnPick(e.NodeId),
            Children =
            [
                EditorControls.IconNode("icon", hasVal ? IconName.Entity : IconName.PickEntity, t.Size.IconSm,
                    new UiStyle { Color = t.Color.Text.Secondary }),
                new UiNode
                {
                    Key = "name",
                    Text = new UiText(text, EditorControls.TextStyleOf(t.Type.Body), Verbatim: hasVal, MaxLines: 1, Overflow: TextOverflow.Ellipsis),
                    Style = new UiStyle { FlexGrow = 1, MinWidth = 0, Color = hasVal ? t.Color.Text.Primary : t.Color.Text.Tertiary },
                },
            ],
        };
        return FieldRow(ctx, spec.Key, spec.Label, btn, modified && !disabled,
            spec.HasDefault ? () => spec.OnEdit(new FieldEdit<string?>(FieldPhase.Set, _ => spec.DefaultValue)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    /// <summary>The names of the bits that are on in one line, and a list with a check mark for each. Bits without a name stand there as their sum.</summary>
    public UiNode Flags(BuildContext ctx, FlagsFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var body = EditorControls.TextStyleOf(t.Type.Body);
        var (inAll, inAny) = (spec.Values.Aggregate(static (a, b) => a & b), spec.Values.Aggregate(static (a, b) => a | b));
        var isMixed = inAll != inAny;
        var options = WithUnnamed(spec.Options, inAny);
        var shown = isMixed ? new UiText(Dash, body) : new UiText(FlagNames(ctx.Messages, spec.Options, inAll), body, Verbatim: options.Any(o => o.Verbatim && (inAll & o.Mask) != 0L));

        var field = OpensList(ctx, spec.Key, spec.Label, shown, faint: isMixed || inAll == 0L, spec.Disabled, () =>
        [
            .. options.Select(option =>
            {
                var state = (inAll & option.Mask) == option.Mask ? UiCheckedState.Checked : (inAny & option.Mask) != 0L ? UiCheckedState.Mixed : UiCheckedState.Unchecked;
                // The list stays open for the next one, and what several Entities differ in becomes the same in all.
                var line = ListLine(t, option.Mask.ToString(CultureInfo.InvariantCulture), option.Label, new UiStates { Checked = state }, () => spec.OnEdit(new FieldEdit<long>(
                    FieldPhase.Set, bits => state == UiCheckedState.Checked ? bits & ~option.Mask : bits | option.Mask)));
                return line with
                {
                    Style = line.Style! with { Gap = t.Space[2] },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "check",
                            Style = new UiStyle { Width = t.Size.IconSm, Height = t.Size.IconSm, FlexShrink = 0, AlignItems = AlignItems.Center, JustifyContent = JustifyContent.Center },
                            Children = state switch
                            {
                                UiCheckedState.Checked => [EditorControls.IconNode("glyph", IconName.Check, t.Size.IconSm)],
                                UiCheckedState.Mixed => [new UiNode { Key = "mixed", Style = new UiStyle { Width = 8, Height = 2, Background = t.Color.Text.Tertiary } }],
                                _ => [],
                            },
                        },
                        new UiNode { Key = "name", Text = new UiText(option.Label, body, Verbatim: option.Verbatim) },
                    ],
                };
            }),
        ]);
        return FieldRow(ctx, spec.Key, spec.Label, field, spec.Disabled is null && !isMixed && spec.DefaultValue is { } usual && inAll != usual,
            spec.DefaultValue is { } d ? () => spec.OnEdit(new FieldEdit<long>(FieldPhase.Set, _ => d)) : null,
            spec.Disabled, labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    /// <summary>What a field of flags reads, such as <c>Loop, Spatial</c>.</summary>
    public static string FlagNames(MessageCatalog messages, IReadOnlyList<FlagOption> options, long bits)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(options);
        return bits == 0L ? messages.Get(I18nKeys.InspectorNone) : string.Join(", ", WithUnnamed(options, bits).Where(o => (bits & o.Mask) != 0L).Select(static o => o.Label));
    }

    private static IReadOnlyList<FlagOption> WithUnnamed(IReadOnlyList<FlagOption> options, long bits) =>
        (bits & ~options.Aggregate(0L, static (named, o) => named | o.Mask)) is not 0L and var rest
            ? [.. options, new FlagOption(rest.ToString(CultureInfo.InvariantCulture), rest, Verbatim: true)] : options;

    public UiNode Curve(BuildContext ctx, CurveFieldSpec spec)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(spec);
        var t = ctx.Tokens;
        var disabled = spec.Disabled is not null;
        const double previewW = 160.0;
        var previewH = spec.Height;
        var strokes = new List<UiVectorStroke>(1);
        if (!spec.Value.IsMixed && spec.Value.Value.Count >= 2)
        {
            var pts = spec.Value.Value;
            var minT = pts.Min(static p => p.Time);
            var maxT = Math.Max(minT + 1e-6, pts.Max(static p => p.Time));
            var minV = pts.Min(static p => p.Value);
            var maxV = Math.Max(minV + 1e-6, pts.Max(static p => p.Value));
            var coords = new (double X, double Y)[pts.Count];
            for (var i = 0; i < pts.Count; i++)
            {
                var nx = (pts[i].Time - minT) / (maxT - minT);
                var ny = 1.0 - (pts[i].Value - minV) / (maxV - minV);
                coords[i] = (4.0 + nx * (previewW - 8.0), 4.0 + ny * (previewH - 8.0));
            }
            strokes.Add(new UiVectorStroke(coords, Width: 1.5, Color: disabled ? t.Color.Text.Disabled : t.Color.Accent.Base));
        }

        var canvas = new UiNode
        {
            Key = "curve",
            Role = UiRole.Image,
            Name = spec.Label,
            VectorPaths = strokes,
            Style = InputBoxStyle(t, disabled, error: false) with
            {
                FlexGrow = 1,
                MinWidth = 60,
                Height = previewH,
                Overflow = OverflowMode.Clip,
            },
        };
        return FieldRow(ctx, spec.Key, spec.Label, canvas, modified: false, onReset: null, spec.Disabled,
            labelTooltip: spec.LabelTooltip, labelVerbatim: spec.LabelVerbatim);
    }

    /// <summary>Converts unit quaternion <c>[x, y, z, w]</c> to XYZ Euler angles in degrees.</summary>
    public static double[] QuatToEulerDeg(double[] q)
    {
        var (x, y, z, w) = (q[0], q[1], q[2], q[3]);
        var sinr = 2.0 * (w * x + y * z);
        var cosr = 1.0 - 2.0 * (x * x + y * y);
        var roll = Math.Atan2(sinr, cosr);

        var sinp = Math.Clamp(2.0 * (w * y - z * x), -1.0, 1.0);
        var pitch = Math.Asin(sinp);

        var siny = 2.0 * (w * z + x * y);
        var cosy = 1.0 - 2.0 * (y * y + z * z);
        var yaw = Math.Atan2(siny, cosy);

        const double rad2Deg = 180.0 / Math.PI;
        return [roll * rad2Deg, pitch * rad2Deg, yaw * rad2Deg];
    }

    /// <summary>Converts XYZ Euler angles in degrees to unit quaternion <c>[x, y, z, w]</c>.</summary>
    public static double[] EulerDegToQuat(double[] deg)
    {
        const double halfDeg2Rad = Math.PI / 360.0;
        var rx = deg[0] * halfDeg2Rad;
        var ry = deg[1] * halfDeg2Rad;
        var rz = deg[2] * halfDeg2Rad;
        var (sx, cx) = (Math.Sin(rx), Math.Cos(rx));
        var (sy, cy) = (Math.Sin(ry), Math.Cos(ry));
        var (sz, cz) = (Math.Sin(rz), Math.Cos(rz));
        return
        [
            sx * cy * cz - cx * sy * sz,
            cx * sy * cz + sx * cy * sz,
            cx * cy * sz - sx * sy * cz,
            cx * cy * cz + sx * sy * sz,
        ];
    }

    private UiNode BuildNumberCell(
        BuildContext ctx,
        string cellKey,
        string name,
        FieldValue<double> value,
        NumberSpec spec,
        bool disabled,
        string? disabledReason,
        UiColor? axisColor,
        Action<FieldEdit<double>> onEdit)
    {
        var t = ctx.Tokens;
        var isEditing = _editing.TryGetValue(cellKey, out var draft);
        var hasError = draft?.Error is not null;

        bool Commit(string raw)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (spec.NoLimit is { } none && value != none) onEdit(new FieldEdit<double>(FieldPhase.Set, _ => none));
                return true;
            }
            var res = NumberFieldMath.Evaluate(trimmed, value.IsMixed ? null : value.Value, spec.Unit);
            if (!res.IsSuccess) return false;
            var settled = NumberFieldMath.TypedValue(spec, res.Value);
            onEdit(new FieldEdit<double>(FieldPhase.Set, _ => settled));
            return true;
        }

        if (isEditing && !disabled)
        {
            return new UiNode
            {
                Key = cellKey,
                Role = UiRole.Textbox,
                Name = name,
                AutoFocus = true,
                TextInput = new UiTextInput
                {
                    Value = draft!.Initial,
                    Style = EditorControls.TextStyleOf(t.Type.Mono),
                    SelectOnFocus = true,
                    SelectionColor = t.Color.Selection.Focused,
                    OnChange = text =>
                    {
                        var check = NumberFieldMath.Evaluate(text, value.IsMixed ? null : value.Value, spec.Unit);
                        draft.Error = check.Error;
                        _options.Rebuild();
                    },
                    OnCommit = Commit,
                    OnReverted = () => _options.Reverted?.Invoke(name),
                    OnEnded = _ =>
                    {
                        _editing.Remove(cellKey);
                        _options.Rebuild();
                    },
                },
                Style = InputBoxStyle(t, disabled: false, error: hasError) with
                {
                    FlexGrow = 1,
                    MinWidth = 0,
                    Padding = Edges.Symmetric(0, 6),
                    Color = t.Color.Text.Primary,
                },
            };
        }

        var unlimited = !value.IsMixed && value.Value == spec.NoLimit;
        // A drag starts at 0 where there is no limit yet.
        double From(double at) => at == spec.NoLimit ? 0.0 : at;
        string Initial() => value.IsMixed || unlimited ? string.Empty : NumberFieldMath.EditText(value.Value, spec);
        var shown = unlimited ? ctx.Messages.Get(I18nKeys.FieldsNoLimit) : Shown(value, spec, axis: axisColor is not null);
        var kids = new List<UiNode>(2);
        if (axisColor is not null) kids.Add(Stripe("axis", disabled ? t.Color.Text.Disabled : axisColor.Value));
        kids.Add(new UiNode
        {
            Key = "value",
            Text = new UiText(shown, EditorControls.TextStyleOf(t.Type.Body, ["tnum"]), Verbatim: true),
            Style = new UiStyle
            {
                FlexGrow = 1,
                MinWidth = 0,
                Margin = axisColor is not null ? AxisPadding : null,
                Color = disabled ? t.Color.Text.Disabled : value.IsMixed || unlimited ? t.Color.Text.Tertiary : t.Color.Text.Primary,
            },
        });

        return new UiNode
        {
            Key = cellKey,
            Role = UiRole.Textbox,
            Name = name,
            Focusable = !disabled,
            Tooltip = disabled ? new UiTooltip(name, Reason: disabledReason) : null,
            States = disabled ? new UiStates { Disabled = true } : null,
            Style = InputBoxStyle(t, disabled, error: false) with
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexGrow = 1,
                MinWidth = 0,
                Overflow = axisColor is not null ? OverflowMode.Clip : null,
                Padding = axisColor is not null ? null : Edges.Symmetric(0, 6),
                Cursor = disabled ? "default" : "ew-resize",
            },
            Variants = disabled ? new UiVariants() : InputVariants(t, error: false),
            OnPointerDown = disabled ? null : e =>
            {
                if (e.Button != 0) return;
                var startVal = value.IsMixed ? 0.0 : From(value.Value);
                var w = _options.Surface()?.Tree.FindLayout(e.NodeId)?.Width ?? 120.0;
                _scrubs[cellKey] = new ScrubState(startVal, w, NumberFieldMath.ScrubSpeed(spec, w, startVal));
                e.Capture();
            },
            OnDrag = disabled ? null : e =>
            {
                if (!_scrubs.TryGetValue(cellKey, out var scrub)) return;
                if (!scrub.Active && Math.Abs(e.X - e.StartX) < t.Motion.Drag.ScrubThreshold) return;
                scrub.Active = true;
                var speed = NumberFieldMath.ScrubSpeed(spec, scrub.Width, scrub.Start) * NumberFieldMath.ModifierFactor(e.Modifiers);
                scrub.Speed = speed;
                scrub.Delta += e.Dx * speed;
                var d = scrub.Delta;
                onEdit(new FieldEdit<double>(FieldPhase.Drag, s => NumberFieldMath.ScrubValue(spec, From(s), d, speed)));
            },
            OnPointerUp = disabled ? null : _ =>
            {
                if (!_scrubs.Remove(cellKey, out var scrub)) return;
                if (scrub.Active)
                {
                    var d = scrub.Delta;
                    var sp = scrub.Speed;
                    onEdit(new FieldEdit<double>(FieldPhase.End, s => NumberFieldMath.ScrubValue(spec, From(s), d, sp)));
                }
                else
                {
                    _editing[cellKey] = new NumberEditState(Initial());
                    _options.Rebuild();
                }
            },
            OnPointerCancel = disabled ? null : () =>
            {
                if (_scrubs.Remove(cellKey, out var scrub) && scrub.Active)
                    onEdit(new FieldEdit<double>(FieldPhase.Cancel, static s => s));
            },
            OnKeyDown = disabled ? null : e =>
            {
                if (e.Key is "ArrowUp" or "ArrowDown")
                {
                    var dir = e.Key == "ArrowUp" ? 1 : -1;
                    e.Stop();
                    onEdit(new FieldEdit<double>(FieldPhase.Step, s => NumberFieldMath.StepValue(spec, From(s), dir, e.Modifiers)));
                }
                else if (e.Key is "Enter" or "F2")
                {
                    e.Stop();
                    _editing[cellKey] = new NumberEditState(Initial());
                    _options.Rebuild();
                }
            },
            Children = kids,
        };
    }

    private UiNode FieldRow(
        BuildContext ctx,
        string key,
        string label,
        UiNode control,
        bool modified,
        Action? onReset,
        string? disabledReason,
        UiNode? labelExtra = null,
        UiTooltip? labelTooltip = null,
        bool labelVerbatim = false,
        double? controlWidth = null,
        double? cardWidth = CardField)
    {
        var t = ctx.Tokens;
        if (_options.Cards)
        {
            var row = new CardRowSpec(key, label, labelTooltip?.Description is { } about ? FirstSentence(about) : null,
                Strong: modified, Disabled: disabledReason is not null, TitleVerbatim: labelVerbatim, HintVerbatim: labelVerbatim, Tooltip: labelTooltip);
            return EditorControls.CardRow(t, row,
            [
                .. modified && onReset is not null ? (UiNode[])[ResetButton(ctx, onReset)] : [],
                new UiNode
                {
                    Key = "control",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, FlexShrink = 0.0, Width = cardWidth },
                    Children = [control],
                },
            ]);
        }
        var labelKids = new List<UiNode>(2)
        {
            new()
            {
                Key = "text",
                Text = new UiText(label, EditorControls.TextStyleOf(modified ? t.Type.BodyStrong : t.Type.Body), Verbatim: labelVerbatim),
                Style = new UiStyle
                {
                    FlexGrow = 1,
                    MinWidth = 0,
                    Color = disabledReason is not null
                        ? t.Color.Text.Disabled
                        : modified ? t.Color.Text.Primary : t.Color.Text.Secondary,
                },
            },
        };
        if (labelExtra is not null) labelKids.Add(labelExtra);

        if (modified && onReset is not null) labelKids.Add(ResetButton(ctx, onReset));

        var resizable = _options.ResizableLabels;
        if (resizable)
        {
            // As if the value was changed, or the fields would move when the first one is.
            var text = Math.Ceiling(MeasureText(new UiText(label, EditorControls.TextStyleOf(t.Type.BodyStrong), Verbatim: labelVerbatim)));
            _widestLabel = Math.Max(_widestLabel, _indent + text + (labelExtra is null ? 0.0 : LabelExtra + LabelGap) + (onReset is null ? 0.0 : ResetSlot + LabelGap));
            _widestField = Math.Max(_widestField, controlWidth ?? 0.0);
        }
        return new UiNode
        {
            Key = key,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                // Beside a label of a fixed width a vector may not have the room for its numbers. Then it goes below.
                FlexWrap = resizable || controlWidth is null ? null : FlexWrap.Wrap,
                AlignItems = AlignItems.Center,
                MinHeight = t.Size.FieldRow,
                Padding = Edges.Symmetric((t.Size.FieldRow - t.Size.Control) / 2.0, _options.PadSides ? t.Size.Pad.Panel : 0.0),
                Gap = new Gap(2.0, resizable ? 0.0 : t.Size.Gap.Inline),
            },
            Children =
            [
                new UiNode
                {
                    Key = "label",
                    Tooltip = labelTooltip,
                    Style = new UiStyle
                    {
                        Width = StartWidth - _indent,
                        MinWidth = resizable ? LeastLabel - _indent : null,
                        FlexShrink = resizable ? 1 : 0,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Gap = LabelGap,
                    },
                    Children = labelKids,
                },
                .. resizable ? (UiNode[])[Split(t)] : [],
                new UiNode
                {
                    Key = "control",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        FlexGrow = 1,
                        FlexShrink = resizable ? 0 : null,
                        FlexBasis = resizable ? LeastField : controlWidth ?? 0.0,
                        MinWidth = 0,
                    },
                    Children = [control],
                },
            ],
        };
    }

    private static UiNode ResetButton(BuildContext ctx, Action onReset) => EditorControls.IconButton(ctx.Tokens, new IconButtonSpec(
        "reset", IconName.Reset, new UiTooltip(ctx.Messages.Get(I18nKeys.FieldsResetToDefault)),
        Size: ResetSlot, Glyph: ctx.Tokens.Size.IconXs, OnClick: _ => onReset()));

    private static string FirstSentence(string text)
    {
        var (latin, chinese) = (text.IndexOf(". ", StringComparison.Ordinal), text.IndexOf('。'));
        return latin >= 0 ? text[..(latin + 1)] : chinese >= 0 ? text[..(chinese + 1)] : text;
    }

    /// <summary>The line between a label and its field. Dragging it in one row moves it in all of them; a double click puts it back.</summary>
    private UiNode Split(DesignTokens t)
    {
        var indent = _indent;
        void Hot(bool hot)
        {
            if (_splitHot == hot) return;
            _splitHot = hot;
            _options.Rebuild();
        }

        return new UiNode
        {
            Key = "split",
            Style = new UiStyle
            {
                Width = SplitWidth,
                AlignSelf = AlignSelf.Stretch,
                FlexShrink = 0,
                JustifyContent = JustifyContent.Center,
                Cursor = "ew-resize",
            },
            HoverIntent = new UiHoverIntent(DockView.SplitterHoverMs, () => Hot(true)),
            OnPointerLeave = () => Hot(false),
            OnPointerDown = e =>
            {
                if (e.Button != 0 || _options.Surface()?.Tree.FindLayout(e.NodeId) is not { Parent: { } row } at) return;
                _splitDrag = (at.X - row.X + indent, row.Width + indent - SplitWidth - _widestField, _labelWidth);
                e.Capture();
            },
            OnDrag = e =>
            {
                if (_splitDrag is not { } from) return;
                LabelWidth = Math.Min(from.Edge + e.X - e.StartX, from.Most);
                _options.Rebuild();
            },
            OnPointerUp = _ =>
            {
                if (_splitDrag is { } from && from.Before != _labelWidth) LabelWidthChosen?.Invoke();
                _splitDrag = null;
            },
            OnPointerCancel = () => _splitDrag = null,
            OnClick = e =>
            {
                if (e.ClickCount != 2) return;
                LabelWidth = null;
                LabelWidthChosen?.Invoke();
                _options.Rebuild();
            },
            Children =
            [
                new UiNode
                {
                    Key = "line",
                    Style = new UiStyle { Width = t.Stroke.Hairline, Background = _splitHot ? t.Color.Border.Strong : UiColor.Transparent },
                    Variants = new UiVariants { Press = new UiPaintStyle { Background = t.Color.Accent.Base } },
                },
            ],
        };
    }

    private static readonly Edges AxisPadding = new(0.0, 3.0, 0.0, 4.0);

    /// <summary>The colored left edge of a box.</summary>
    private static UiNode Stripe(string key, UiColor color) => new()
    {
        Key = key,
        Style = new UiStyle { Width = StripeWidth, Height = DimensionValue.Percent(100), FlexShrink = 0, Background = color },
    };

    /// <summary>Whether a unit is written right after the number.</summary>
    private static bool IsSuffix(string unit) => unit is "°" or "°/s" or "%";

    /// <summary>A number as its box shows it. Beside an axis a longer unit is left to the tooltip of the label.</summary>
    private static string Shown(FieldValue<double> value, NumberSpec spec, bool axis)
    {
        if (value.IsMixed) return Dash;
        var number = NumberFieldMath.FormatNumber(value.Value, spec);
        return spec.Unit is not { } unit ? number : IsSuffix(unit) ? number + unit : axis ? number : $"{number} {unit}";
    }

    // shortcut: without a text engine, which is only so where nothing is drawn, a character counts as 8 px.
    private double MeasureText(UiText text) => _options.Measure?.Invoke(text) ?? text.PlainText.Length * 8.0;

    private static UiStyle InputBoxStyle(DesignTokens t, bool disabled, bool error) => new()
    {
        Height = t.Component.Input.Height,
        Radius = t.Component.Input.Radius,
        Background = disabled ? t.Color.Surface.Control : t.Component.Input.Fill,
        Border = new UiBorder(t.Stroke.Hairline, error ? t.Color.Status.Danger : t.Component.Input.Border),
        AlignItems = AlignItems.Center,
    };

    private static UiVariants InputVariants(DesignTokens t, bool error) => new()
    {
        Hover = new UiPaintStyle { Border = new UiBorder(t.Stroke.Hairline, error ? t.Color.Status.Danger : t.Component.Input.BorderHover) },
        FocusVisible = EditorControls.FocusRing(t),
    };
}
