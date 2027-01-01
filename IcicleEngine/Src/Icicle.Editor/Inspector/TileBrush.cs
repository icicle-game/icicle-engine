using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;

namespace Icicle.Editor.Inspector;

public static class TileBrush
{
    public static AssetDocuments<TileMap> Documents(AssetCatalogue assets, Action<EditorToast> toast, Action rebuild) =>
        new(new(assets, TileMap.Kind.Id, AssetSuffixes.TileMap,
            static (_, json) => Task.FromResult(TileMap.Parse(json ?? throw new FormatException("Missing TileMap."))),
            Paths.BaseName, static map => map.ToJson(), toast, rebuild));
}
