using Icicle.Editor.Assets;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Dnd;

/// <summary>Builds the floating pointer capsule preview drawn on <see cref="UiLayer.Drag"/> during drag-and-drop.</summary>
public static class DragPreview
{
    public static UiNode Build(
        DesignTokens tokens,
        MessageCatalog messages,
        UiDragPayload payload,
        Func<string, IconName> assetKindIcon,
        bool copying = false)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(assetKindIcon);

        var others = DragPayloads.CountOf(payload) - 1;
        var textStyle = EditorControls.TextStyleOf(tokens.Type.Body);
        var children = new List<UiNode>(4);
        if (copying)
        {
            children.Add(EditorControls.IconNode("copy", IconName.Add, tokens.Size.Icon,
                new UiStyle { Color = tokens.Color.Text.Primary }));
        }
        children.Add(EditorControls.IconNode("icon", IconOf(payload, assetKindIcon), tokens.Size.Icon,
            new UiStyle { Color = tokens.Color.Text.Secondary }));
        children.Add(new UiNode
        {
            Key = "name",
            Style = new UiStyle { Color = tokens.Color.Text.Primary, FlexShrink = 1, MinWidth = 0 },
            Text = new UiText(payload.Label, textStyle, Verbatim: true),
        });
        if (others > 0)
        {
            children.Add(new UiNode
            {
                Key = "more",
                Style = new UiStyle { Color = tokens.Color.Text.Secondary, FlexShrink = 0 },
                Text = new UiText(messages.Format(I18nKeys.DndMore, ("n", others)), textStyle),
            });
        }
        return new UiNode
        {
            Key = "drag-preview",
            Style = new UiStyle
            {
                Height = 24,
                MaxWidth = 240,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 6,
                Padding = Edges.Symmetric(0, 8),
                Radius = tokens.Radius.Sm,
                Background = tokens.Color.Surface.Overlay,
                Shadows = tokens.ElevationShadows(ElevationLevel.Low),
            },
            Children = children,
        };
    }

    public static UiNode Build(BuildContext ctx, UiDragPayload payload, AssetCatalogue assets, bool copying = false)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(assets);
        return Build(ctx.Tokens, ctx.Messages, payload, kind => assets.LookOf(kind, ctx.Tokens).Icon, copying);
    }

    private static IconName IconOf(UiDragPayload payload, Func<string, IconName> assetKindIcon)
    {
        if (DragPayloads.TabOf(payload) is { } tab)
            return PanelCatalog.TryGet(tab.Panel, out var spec) ? spec!.Icon : IconName.File;
        if (payload.Kind == DragPayloadKinds.Entities)
            return IconName.Entity;
        var assets = DragPayloads.AssetsOf(payload);
        return assetKindIcon(assets is { Kinds.Length: > 0 } ? assets.Kinds[0] : string.Empty);
    }
}
