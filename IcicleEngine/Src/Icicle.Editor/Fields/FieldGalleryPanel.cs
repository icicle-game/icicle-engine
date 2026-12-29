using System.Collections.Immutable;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.UI;

namespace Icicle.Editor.Fields;

/// <summary>
/// Panel showing every core <see cref="EditorFields"/> widget across all six visual states
/// (normal, hover, focus, modified, disabled, mixed) side by side while remaining live and interactive.
/// </summary>
public sealed class FieldGalleryPanel : IEditorPanel
{
    private static readonly ImmutableArray<string> Looks =
        ["normal", "hover", "focus", "modified", "disabled", "mixed"];

    private static readonly UiColor DefaultTint = new(0.14f, 0.67f, 0.91f, 1.0f);
    private static readonly UiColor ModifiedTint = new(0.9f, 0.35f, 0.2f, 1.0f);

    private readonly EditorFields _fields;
    private readonly Action _rebuild;
    private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> _starts = new(StringComparer.Ordinal);
    private bool _scaleLock = true;
    private int _version;

    public FieldGalleryPanel(EditorFields fields, Action rebuild)
    {
        _fields = fields ?? throw new ArgumentNullException(nameof(fields));
        _rebuild = rebuild ?? throw new ArgumentNullException(nameof(rebuild));
    }

    /// <inheritdoc />
    public int Version => _version;

    /// <summary>Marks the panel's build boundary dirty when shared <see cref="EditorFields"/> state changes.</summary>
    public void Invalidate() => _version++;

    private void Bump()
    {
        _version++;
        _rebuild();
    }

    private FieldValue<T> ReadValue<T>(string key, FieldValue<T> initial) where T : notnull =>
        _values.TryGetValue(key, out var held) ? FieldValue<T>.Of((T)held) : initial;

    private Action<FieldEdit<T>> OnEdit<T>(string key, FieldValue<T> initial, T fallback) where T : notnull =>
        e =>
        {
            var held = ReadValue(key, initial);
            var now = held.IsMixed ? fallback : held.Value;
            if (e.Phase is FieldPhase.Set or FieldPhase.Step)
            {
                _values[key] = e.Apply(now);
            }
            else
            {
                var start = _starts.TryGetValue(key, out var s) ? (T)s : now;
                _values[key] = e.Apply(start);
                if (e.Phase == FieldPhase.Drag) _starts[key] = start;
                else _starts.Remove(key);
            }
            Bump();
        };

    private Action<FieldEdit<double[]>> OnVectorEdit(string key, IReadOnlyList<FieldValue<double>> initial, double[] fallback) =>
        e =>
        {
            double[] now;
            if (_values.TryGetValue(key, out var held))
            {
                now = (double[])held;
            }
            else
            {
                var hasMixed = false;
                for (var i = 0; i < initial.Count; i++)
                {
                    if (initial[i].IsMixed) { hasMixed = true; break; }
                }
                if (hasMixed)
                {
                    now = [.. fallback];
                }
                else
                {
                    now = new double[initial.Count];
                    for (var i = 0; i < initial.Count; i++) now[i] = initial[i].Value;
                }
            }

            if (e.Phase is FieldPhase.Set or FieldPhase.Step)
            {
                _values[key] = e.Apply(now);
            }
            else
            {
                var start = _starts.TryGetValue(key, out var s) ? (double[])s : now;
                _values[key] = e.Apply(start);
                if (e.Phase == FieldPhase.Drag) _starts[key] = start;
                else _starts.Remove(key);
            }
            Bump();
        };

    private static (UiNode Node, bool Hit) PinFirst(UiNode node, bool focusVisible)
    {
        var variant = focusVisible ? node.Variants?.FocusVisible : node.Variants?.Hover;
        if (variant is not null)
        {
            var styled = (node.Style ?? UiStyle.Empty).WithPaint(variant);
            return (node with { Style = styled }, true);
        }
        if (node.Children is null || node.Children.Count == 0)
            return (node, false);

        var done = false;
        var next = new UiNode[node.Children.Count];
        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];
            if (done)
            {
                next[i] = child;
                continue;
            }
            var (pinned, hit) = PinFirst(child, focusVisible);
            done = hit;
            next[i] = pinned;
        }
        return (done ? node with { Children = next } : node, done);
    }

    private UiNode BuildColumn(BuildContext ctx, string look)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        string G(string key) => msg.Get("fieldGallery", key);

        var changed = look == "modified";
        var mixed = look == "mixed";
        var disabled = look == "disabled" ? G("locked") : null;

        FieldValue<T> Pick<T>(T normal, T modified) where T : notnull =>
            mixed ? FieldValue<T>.Mixed : changed ? FieldValue<T>.Of(modified) : FieldValue<T>.Of(normal);

        (string Key, FieldValue<T> Value, Action<FieldEdit<T>> Edit) Scalar<T>(string key, T normal, T modified, T def)
            where T : notnull
        {
            var full = $"{look}/{key}";
            var initial = Pick(normal, modified);
            return (full, ReadValue(full, initial), OnEdit(full, initial, def));
        }

        VectorFieldSpec Vector(
            string key,
            string label,
            double[] normal,
            double[] modified,
            double[] def,
            NumberSpec? number = null,
            VectorLockSpec? lockSpec = null)
        {
            var full = $"{look}/{key}";
            var initial = mixed
                ? new[] { FieldValue<double>.Mixed, FieldValue<double>.Of(normal[1]), FieldValue<double>.Mixed }
                : (changed ? modified : normal).Select(FieldValue<double>.Of).ToArray();
            var shown = _values.TryGetValue(full, out var held)
                ? ((double[])held).Select(FieldValue<double>.Of).ToArray()
                : initial;
            return new VectorFieldSpec(
                Key: full,
                Label: label,
                Values: shown,
                OnEdit: OnVectorEdit(full, initial, def),
                Number: number,
                DefaultValue: def,
                Disabled: disabled,
                Lock: lockSpec);
        }

        DropdownOption[] blend =
        [
            new("opaque", G("opaque")),
            new("masked", G("masked")),
            new("additive", G("additive")),
        ];

        var name = Scalar("name", "toon-mascot", "toon-mascot-2", "toon-mascot");
        var speed = Scalar("speed", 0.65, 2.5, 0.65);
        var opacity = Scalar("opacity", 1.0, 0.4, 1.0);
        var shadows = Scalar("shadows", true, false, true);
        var enabled = Scalar("enabled", false, true, false);
        var tint = Scalar("tint", DefaultTint, ModifiedTint, DefaultTint);
        var blendMode = Scalar("blend", "opaque", "additive", "opaque");
        var exposure = Scalar("exposure", 1.0, 3.5, 1.0);

        UiNode[] rows =
        [
            _fields.Text(ctx, new TextFieldSpec(name.Key, G("name"), name.Value, name.Edit, DefaultValue: "toon-mascot", Disabled: disabled)),
            _fields.Number(ctx, new NumberFieldSpec(speed.Key, G("speed"), speed.Value, speed.Edit, DefaultValue: 0.65, Disabled: disabled)),
            _fields.Number(ctx, new NumberFieldSpec(
                opacity.Key,
                G("opacity"),
                opacity.Value,
                opacity.Edit,
                Number: new NumberSpec(Min: 0.0, Max: 1.0, SoftMin: 0.0, SoftMax: 1.0),
                DefaultValue: 1.0,
                Disabled: disabled)),
            _fields.Vector(ctx, Vector("position", G("position"), [0, 0, 0], [0, 0, 0.7], [0, 0, 0], new NumberSpec(Unit: "m"))),
            _fields.Vector(ctx, Vector("rotation", G("rotation"), [0, 0, 0], [0, 45, 0], [0, 0, 0], new NumberSpec(Unit: "°"))),
            _fields.Vector(ctx, Vector(
                "scale",
                G("scale"),
                [1, 1, 1],
                [2, 2, 2],
                [1, 1, 1],
                lockSpec: new VectorLockSpec(_scaleLock, () =>
                {
                    _scaleLock = !_scaleLock;
                    Bump();
                }))),
            _fields.Checkbox(ctx, new FieldSpec<bool>(shadows.Key, G("castShadows"), shadows.Value, shadows.Edit, HasDefault: true, DefaultValue: true, Disabled: disabled)),
            _fields.Toggle(ctx, new FieldSpec<bool>(enabled.Key, G("enabled"), enabled.Value, enabled.Edit, HasDefault: true, DefaultValue: false, Disabled: disabled)),
            _fields.Color(ctx, new ColorFieldSpec(tint.Key, G("tint"), tint.Value, tint.Edit, DefaultValue: DefaultTint, Disabled: disabled)),
            _fields.Dropdown(ctx, new DropdownFieldSpec(blendMode.Key, G("blendMode"), blendMode.Value, blend, blendMode.Edit, DefaultValue: "opaque", Disabled: disabled)),
            _fields.Slider(ctx, new SliderFieldSpec(exposure.Key, G("exposure"), exposure.Value, 0.0, 10.0, exposure.Edit, DefaultValue: 1.0, Disabled: disabled)),
        ];

        var pinHover = look == "hover";
        var pinFocus = look == "focus";
        var children = new UiNode[rows.Length + 1];
        children[0] = new UiNode
        {
            Key = "heading",
            Text = new UiText(G(look), EditorControls.TextStyleOf(t.Type.Heading)),
            Style = new UiStyle
            {
                Padding = Edges.Symmetric(8.0, 0.0),
                Color = t.Color.Text.Primary,
            },
        };
        for (var i = 0; i < rows.Length; i++)
        {
            children[i + 1] = pinHover || pinFocus
                ? PinFirst(rows[i], focusVisible: pinFocus).Node
                : rows[i];
        }

        return new UiNode
        {
            Key = look,
            Style = new UiStyle
            {
                Width = 320.0,
                FlexShrink = 0.0,
                FlexDirection = FlexDirection.Column,
                Padding = new Edges(0.0, t.Size.Pad.Panel, 12.0, t.Size.Pad.Panel),
            },
            Children = children,
        };
    }

    /// <inheritdoc />
    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var columns = new UiNode[Looks.Length];
        for (var i = 0; i < Looks.Length; i++)
            columns[i] = BuildColumn(ctx, Looks[i]);

        return new UiNode
        {
            Key = "field-gallery",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                MinHeight = 0.0,
                Overflow = OverflowMode.Scroll,
                ScrollAxis = ScrollAxis.Y,
                FlexDirection = FlexDirection.Row,
                FlexWrap = FlexWrap.Wrap,
                AlignContent = AlignContent.Start,
                Gap = new Gap(0.0, 8.0),
                Padding = Edges.Symmetric(4.0, 0.0),
            },
            Children = columns,
        };
    }
}
