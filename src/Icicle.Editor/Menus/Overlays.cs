using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Menus;

public sealed record PopoverSpec(
    string Key,
    UiAnchorTarget Anchor,
    Action<bool> OnClose,
    IReadOnlyList<UiNode> Children,
    UiPlacement Placement = UiPlacement.BottomStart);

public sealed record ModalSpec(
    string Key,
    string Title,
    Action OnCancel,
    bool Dismissable,
    IReadOnlyList<UiNode> Children,
    Action? OnConfirm = null);

/// <summary>Overlay portal containers for anchored popovers and centered modal dialogs with backdrop scrim.</summary>
public static class Overlays
{
    public static UiNode Popover(DesignTokens tokens, PopoverSpec spec)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);
        return new UiNode
        {
            Key = spec.Key,
            Role = UiRole.Dialog,
            Presence = UiPresenceMode.FadeSlide,
            Portal = new UiPortal(
                UiLayer.Overlay,
                Anchor: new UiPortalAnchor(spec.Anchor, spec.Placement, Offset: 4.0),
                OnDismiss: reason => spec.OnClose(reason == UiDismissReason.Escape)),
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                Padding = tokens.Space[2],
                Background = tokens.Color.Surface.Overlay,
                Radius = tokens.Radius.Md,
                Border = new UiBorder(tokens.Stroke.Hairline, tokens.Color.Border.Default),
                Shadows = tokens.ElevationShadows(ElevationLevel.Mid),
            },
            Children = spec.Children,
        };
    }

    public static UiNode Modal(DesignTokens tokens, ModalSpec spec)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(spec);
        return new UiNode
        {
            Key = spec.Key,
            Presence = UiPresenceMode.Fade,
            Portal = new UiPortal(
                UiLayer.Overlay,
                Modal: true,
                OnDismiss: reason =>
                {
                    if (reason == UiDismissReason.Escape) spec.OnCancel();
                }),
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = 0.0,
                Top = 0.0,
                Width = DimensionValue.Percent(100),
                Height = DimensionValue.Percent(100),
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Background = tokens.Color.Scrim,
            },
            OnClick = _ =>
            {
                if (spec.Dismissable) spec.OnCancel();
            },
            Children =
            [
                new UiNode
                {
                    Key = "dialog",
                    Role = UiRole.Dialog,
                    Name = spec.Title,
                    Interactive = true,
                    Transition = UiTransitionMode.None,
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Column,
                        Background = tokens.Color.Surface.Overlay,
                        Radius = tokens.Radius.Lg,
                        Border = new UiBorder(tokens.Stroke.Hairline, tokens.Color.Border.Default),
                        Shadows = tokens.ElevationShadows(ElevationLevel.High),
                    },
                    OnKeyDown = e =>
                    {
                        if (e.Chord != "Enter" || spec.OnConfirm is null) return;
                        e.Stop();
                        spec.OnConfirm();
                    },
                    Children = spec.Children,
                },
            ],
        };
    }
}
