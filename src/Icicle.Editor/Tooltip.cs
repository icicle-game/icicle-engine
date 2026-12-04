using System.Globalization;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

/// <summary>Builds command tooltip descriptors and floating <see cref="UiRole.Tooltip"/> views for <see cref="UiTree.TooltipView"/>.</summary>
public static class Tooltip
{
    public const double MaxWidth = 280.0;

    /// <summary>Builds the <see cref="UiTooltip"/> for <paramref name="command"/> including first shortcut, description, and disabled reason.</summary>
    public static UiTooltip CommandTooltip(
        EditorCommand command,
        MessageCatalog messages,
        IReadOnlyList<string> keys,
        CommandContext context)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(context);
        return new UiTooltip(
            Title: command.Title(messages),
            Description: command.Description?.Invoke(messages),
            Shortcut: keys.Count > 0 ? keys[0] : null,
            Reason: command.Enabled?.Invoke(context)?.Invoke(messages));
    }

    /// <summary>Renders a <see cref="UiTooltip"/> as a styled overlay card.</summary>
    public static UiNode TooltipView(DesignTokens tokens, UiTooltip tip)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(tip);

        var children = new List<UiNode>
        {
            BuildTitleRow(tokens, tip),
        };
        if (tip.Description is not null)
            children.Add(BelowLine(tokens, "description", tip.Description));
        if (tip.Data is not null)
        {
            for (var i = 0; i < tip.Data.Count; i++)
            {
                children.Add(new UiNode
                {
                    Key = string.Create(CultureInfo.InvariantCulture, $"data-{i}"),
                    Text = new UiText(
                        tip.Data[i],
                        EditorControls.TextStyleOf(tokens.Type.Caption),
                        Verbatim: true,
                        Wrap: TextWrap.Anywhere,
                        MaxLines: 3),
                    Style = new UiStyle
                    {
                        Color = tokens.Color.Text.Tertiary,
                        Margin = new Edges(tokens.Space[1], 0, 0, 0),
                    },
                });
            }
        }
        if (tip.Reason is not null)
            children.Add(BelowLine(tokens, "reason", tip.Reason));

        return new UiNode
        {
            Key = "tooltip",
            Role = UiRole.Tooltip,
            Name = tip.Title,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                MaxWidth = MaxWidth,
                Padding = Edges.Symmetric(tokens.Space[1], tokens.Space[2]),
                Radius = tokens.Radius.Sm,
                Background = tokens.Color.Surface.Overlay,
                Border = new UiBorder(tokens.Stroke.Hairline, tokens.Color.Border.Default),
                Shadows = tokens.ElevationShadows(ElevationLevel.Low),
            },
            Children = children,
        };
    }

    /// <summary>Wraps <see cref="TooltipView"/> in an anchored <see cref="UiLayer.Tooltip"/> portal.</summary>
    public static UiNode TooltipPortal(DesignTokens tokens, UiTooltip tip, UiAnchorTarget anchor) =>
        TooltipView(tokens, tip) with
        {
            Portal = new UiPortal(
                UiLayer.Tooltip,
                Anchor: new UiPortalAnchor(anchor, tip.Placement ?? UiPlacement.BottomStart, Offset: 4.0)),
        };

    private static UiNode BuildTitleRow(DesignTokens tokens, UiTooltip tip)
    {
        var kids = new List<UiNode>(2)
        {
            new()
            {
                Key = "text",
                Text = new UiText(tip.Title, EditorControls.TextStyleOf(tokens.Type.Body), MaxLines: 1),
                Style = new UiStyle { Color = tokens.Color.Text.Primary, FlexGrow = 1, FlexShrink = 1, MinWidth = 0 },
            },
        };
        if (tip.Shortcut is not null)
        {
            kids.Add(new UiNode
            {
                Key = "shortcut",
                Text = new UiText(tip.Shortcut, EditorControls.TextStyleOf(tokens.Type.Caption), Verbatim: true),
                Style = new UiStyle { Color = tokens.Color.Text.Tertiary, FlexShrink = 0 },
            });
        }
        return new UiNode
        {
            Key = "title",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = tokens.Space[3] },
            Children = kids,
        };
    }

    private static UiNode BelowLine(DesignTokens tokens, string key, string content) =>
        new()
        {
            Key = key,
            Text = new UiText(content, EditorControls.TextStyleOf(tokens.Type.Body), Wrap: TextWrap.Word, MaxLines: 2),
            Style = new UiStyle
            {
                Color = tokens.Color.Text.Secondary,
                Margin = new Edges(tokens.Space[1], 0, 0, 0),
            },
        };
}
