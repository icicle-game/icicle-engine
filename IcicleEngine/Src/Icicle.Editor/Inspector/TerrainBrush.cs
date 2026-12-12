using System.Globalization;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Undo;
using Icicle.UI;

namespace Icicle.Editor.Inspector;

public static class TerrainBrush
{
    public static AssetDocuments<TerrainField> Documents(AppSession main, Action<EditorToast> toast, Action rebuild) =>
        new(new(main, TerrainField.Kind.Id, AssetSuffixes.Terrain,
            static (_, json) => Task.FromResult(TerrainField.Parse(json ?? throw new FormatException("Missing terrain."))),
            Paths.BaseName, static field => field.ToJson(), toast, rebuild));

    public static Task<bool> ApplyAsync(AssetDocument<TerrainField> doc, IUndoRecorder group,
        int x, int z, float radius, float amount)
    {
        if (doc.File is not { } field) return Task.FromResult(false);
        var next = field.Raise(new(x, z), radius, amount);
        return ReferenceEquals(field, next) ? Task.FromResult(false) : doc.CommitAsync(next, group);
    }
}

public sealed partial class InspectorPanel
{
    private readonly AssetDocuments<TerrainField> _terrains;
    private int _terrainX, _terrainZ;
    private float _radius = 2, _strength = 1;
    private bool _lower;

    private IReadOnlyList<UiNode> BuildTerrain(BuildContext ctx, string path)
    {
        var doc = _terrains.At(path);
        if (doc.Doc is not { } field)
            return doc.Error is null ? [] : [Padded(Caption(ctx, "terrain-error", doc.Error, verbatim: true))];
        var m = ctx.Messages;
        var t = ctx.Tokens;
        var nodes = new List<UiNode>
        {
            Padded(EditorControls.Segmented(t, new SegmentedSpec("sculpt", m.Get(I18nKeys.InspectorTerrainBrush),
                _lower ? "lower" : "raise",
                [new("raise", m.Get(I18nKeys.InspectorRaiseHeight)), new("lower", m.Get(I18nKeys.InspectorLowerHeight))],
                value => { _lower = value == "lower"; Invalidate(); }))),
        };
        void Number(string key, string label, double value, double min, double max, bool integer, Action<double> set)
        {
            nodes.Add(_options.Fields.Number(ctx, new NumberFieldSpec(path + "/" + key, label, value,
                edit =>
                {
                    if (edit.Phase == FieldPhase.Cancel) return;
                    set(Math.Clamp(edit.Apply(value), min, max));
                    Invalidate();
                }, new NumberSpec(Integer: integer, Min: min, Max: max, Step: integer ? 1 : .1))));
        }
        const int limit = TerrainField.Limit - 512;
        Number("radius", m.Get(I18nKeys.InspectorTerrainRadius), _radius, 1, 64, true, x => _radius = (float)x);
        Number("strength", m.Get(I18nKeys.InspectorTerrainStrength), _strength, .1, 100, false, x => _strength = (float)x);
        Number("x", "X", _terrainX, -limit, limit, true, x => _terrainX = (int)x);
        Number("z", "Z", _terrainZ, -limit, limit, true, z => _terrainZ = (int)z);

        const int width = TerrainPatch.Size + 1;
        for (int row = 0; row < width; row++)
        {
            var cells = new List<UiNode>(width);
            for (int col = 0; col < width; col++)
            {
                int x = _terrainX + col, z = _terrainZ + row;
                double height = field[x, z];
                double v = .5 + .5 * Math.Tanh(height / 3);
                string label = height.ToString("0.#", CultureInfo.InvariantCulture);
                cells.Add(new UiNode
                {
                    Key = $"h-{x}-{z}", Name = $"({x}, {z}) {label}", Role = UiRole.Button,
                    Text = label.Length > 3 ? null : new UiText(label, EditorControls.TextStyleOf(t.Type.Caption)),
                    Style = new UiStyle
                    {
                        MinWidth = 0, Width = 24, Height = 24, FlexShrink = 1, Radius = t.Radius.Sm,
                        Background = new UiColor(.08 + .77 * v, .28 + .46 * v, .54 - .34 * v, 1),
                        Color = v > .35 ? new UiColor(.05, .09, .1, 1) : new UiColor(1, 1, 1, 1),
                        AlignItems = AlignItems.Center, JustifyContent = JustifyContent.Center,
                    },
                    Variants = new UiVariants { Hover = new UiPaintStyle { Background = t.Color.Accent.Base } },
                    OnClick = _ => EditorAsync.Track(_options.Main.Undo.GroupAsync(
                        msg => msg.Get(I18nKeys.InspectorTerrainBrush),
                        g => TerrainBrush.ApplyAsync(doc, g, x, z, _radius, _lower ? -_strength : _strength)), "inspector.terrain"),
                });
            }
            nodes.Add(Padded(new UiNode
            {
                Key = $"sample-{row}", Children = cells,
                Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = 1, Height = 25 },
            }));
        }
        return nodes;
    }
}
