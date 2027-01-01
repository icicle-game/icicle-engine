using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Undo;

namespace Icicle.Editor.Inspector;

public static class TileBrush
{
    public static AssetDocuments<TileMap> Documents(AssetCatalogue assets, Action<EditorToast> toast, Action rebuild) =>
        new(new(assets, TileMap.Kind.Id, AssetSuffixes.TileMap,
            static (_, json) => Task.FromResult(TileMap.Parse(json ?? throw new FormatException("Missing TileMap."))),
            Paths.BaseName, static map => map.ToJson(), toast, rebuild));

    public static Task<bool> ApplyAsync(AssetDocument<TileMap> doc, IUndoRecorder group, int layer,
        TileArea area, int tile, bool fill = false)
    {
        if (doc.File is not { } map) return Task.FromResult(false);
        var next = fill ? map.Fill(layer, area.X, area.Y, tile) : map.Paint(layer, area, tile);
        return ReferenceEquals(map, next) ? Task.FromResult(false) : doc.CommitAsync(next, group);
    }
}
