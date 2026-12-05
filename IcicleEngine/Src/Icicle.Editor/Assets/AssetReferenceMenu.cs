using System.Text.Json.Nodes;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;

namespace Icicle.Editor.Assets;

/// <summary>Builds context-menu entries that copy the ID, reference, or path of an asset reference.</summary>
public static class AssetReferenceMenu
{
    public static IReadOnlyList<MenuEntry> Entries(DetailedShownAsset asset, string reference)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(reference);

        MenuEntry Entry(string command, Func<MessageCatalog, string>? disabled) => new MenuCommand(
            Command: command,
            Args: new JsonObject { ["ref"] = reference },
            Keyless: true,
            DisabledReason: disabled);

        return
        [
            Entry("assets.copy-id", asset.Id is null ? static m => m.Get(I18nKeys.AssetsRequiresId) : null),
            Entry("assets.copy-reference", null),
            Entry("assets.copy-path", asset.Path is null ? static m => m.Get(I18nKeys.AssetsRequiresFile) : null),
        ];
    }
}
