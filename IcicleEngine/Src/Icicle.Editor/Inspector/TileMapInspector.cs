using System.Globalization;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.UI;

namespace Icicle.Editor.Inspector;

public sealed partial class InspectorPanel
{
    private readonly AssetDocuments<TileMap> _tileMaps;
    private string _brush = "paint";
    private int _tileId = 1, _tileSize = 1, _tileLayer, _tileX, _tileY;
    private bool _overFillLimit;

    private IReadOnlyList<UiNode> BuildTileMap(BuildContext ctx, string path)
    {
        var doc = _tileMaps.At(path);
        if (doc.Doc is not { } map)
            return doc.Error is null ? [] : [Padded(Caption(ctx, "tile-error", doc.Error, verbatim: true))];
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var layer = Math.Min(_tileLayer, map.Layers.Count - 1);
        var firstX = Math.Min(_tileX, map.Width - 1);
        var firstY = Math.Min(_tileY, map.Height - 1);
        var nodes = new List<UiNode>
        {
            Padded(Caption(ctx, "bounds", $"{map.Width} × {map.Height}  {map.TileSetRef}", verbatim: true)),
            _options.Fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: path + "/layer", Label: m.Get(I18nKeys.InspectorTileLayer), Value: map.Layers[layer],
                Options: map.Layers.Select(name => new DropdownOption(name, name)).ToArray(),
                OnEdit: e =>
                {
                    if (e.Phase == FieldPhase.Cancel) return;
                    _tileLayer = map.Layers.ToList().IndexOf(e.Apply(map.Layers[layer]));
                    if (_tileLayer < 0) _tileLayer = 0;
                    Invalidate();
                })),
            Padded(EditorControls.Segmented(t, new SegmentedSpec("tile-tool", m.Get(I18nKeys.InspectorTileBrush), _brush,
                [new("paint", m.Get(I18nKeys.InspectorTilePaint)), new("erase", m.Get(I18nKeys.InspectorTileErase)),
                    new("fill", m.Get(I18nKeys.InspectorTileFill))], value => { _brush = value; Invalidate(); }))),
        };
        void Number(string key, string label, int value, int min, int max, Action<int> set)
        {
            nodes.Add(_options.Fields.Number(ctx, new NumberFieldSpec(path + "/" + key, label, value,
                edit =>
                {
                    if (edit.Phase == FieldPhase.Cancel) return;
                    set((int)Math.Clamp(edit.Apply(value), min, max));
                    Invalidate();
                }, new NumberSpec(Integer: true, Min: min, Max: max, Step: 1))));
        }
        if (_brush != "erase") Number("tile-id", m.Get(I18nKeys.InspectorTileId), _tileId, 1, int.MaxValue, v => _tileId = v);
        if (_brush != "fill") Number("size", m.Get(I18nKeys.InspectorTileSize), _tileSize, 1, 64, v => _tileSize = v);
        const int side = 8;
        if (map.Width > side) Number("origin-x", "X", firstX, 0, map.Width - 1, v => _tileX = v);
        if (map.Height > side) Number("origin-y", "Y", firstY, 0, map.Height - 1, v => _tileY = v);

        void Paint(int x, int y)
        {
            var area = new TileArea(x, y, Math.Min(_tileSize, map.Width - x), Math.Min(_tileSize, map.Height - y));
            var tile = _brush == "erase" ? 0 : _tileId;
            var fill = _brush == "fill";
            _overFillLimit = false;
            EditorAsync.Track(_options.Main.Undo.GroupAsync(msg => msg.Get(I18nKeys.InspectorTileBrush), async group =>
            {
                try { await TileBrush.ApplyAsync(doc, group, layer, area, tile, fill); }
                catch (TileFillLimitException)
                {
                    _overFillLimit = true;
                    Invalidate();
                }
            }), "inspector.tile_brush");
        }

        for (int row = Math.Min(side, map.Height - firstY) - 1; row >= 0; row--)
        {
            var cells = new List<UiNode>();
            for (int col = 0; col < Math.Min(side, map.Width - firstX); col++)
            {
                int x = col + firstX, y = row + firstY;
                var id = map[layer, x, y];
                cells.Add(new UiNode
                {
                    Key = $"cell-{x}-{y}", Name = $"{map.Layers[layer]} ({x}, {y}) · {id}", Role = UiRole.Button,
                    Text = id == 0 ? null : new UiText(id.ToString(CultureInfo.InvariantCulture), EditorControls.TextStyleOf(t.Type.Caption)),
                    Style = new UiStyle
                    {
                        MinWidth = 0, Width = 26, Height = 26, FlexShrink = 1, Radius = t.Radius.Sm,
                        Background = id == 0 ? t.Color.Surface.Input : t.Color.Surface.Raised,
                        Color = id == _tileId ? t.Color.Accent.Base : t.Color.Text.Primary,
                        AlignItems = AlignItems.Center, JustifyContent = JustifyContent.Center,
                    },
                    Variants = new UiVariants { Hover = new UiPaintStyle { Background = t.Color.Accent.Base } },
                    OnClick = _ => Paint(x, y),
                });
            }
            nodes.Add(Padded(new UiNode
            {
                Key = $"row-{row}", Children = cells,
                Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = 2, Height = 28 },
            }));
        }
        if (_overFillLimit) nodes.Add(Padded(Caption(ctx, "tile-limit", m.Get(I18nKeys.InspectorTileLimit))));
        return nodes;
    }
}
