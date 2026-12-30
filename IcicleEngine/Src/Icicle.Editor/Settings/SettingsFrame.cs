using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Settings;

/// <summary>The window that the Settings of the Editor and those of a Project show their pages in: a title, the list of pages, and the open page.</summary>
internal static class SettingsFrame
{
    private const double Width = 800.0;
    private const double Height = 600.0;
    private const double Margin = 16.0;
    private const double NavWidth = 200.0;

    internal sealed record Page(string Id, string Title, IconName Icon);

    /// <param name="scrolls">Whether the page as a whole scrolls, not a list of its own.</param>
    public static UiNode Build(
        BuildContext ctx,
        UiTree? tree,
        string key,
        string title,
        IReadOnlyList<Page> pages,
        string page,
        Action<string> select,
        Action cancel,
        Action close,
        IReadOnlyList<UiNode> content,
        bool scrolls = true)
    {
        var t = ctx.Tokens;
        var windowWidth = tree is { Width: > 0.0 } ? tree.Width : Width;
        var windowHeight = tree is { Height: > 0.0 } ? tree.Height : Height;
        UiNode Label(TypeToken type, string text, UiColor? color = null) => new()
        {
            Key = "label",
            Text = new UiText(text, EditorControls.TextStyleOf(type)),
            Style = color is { } c ? new UiStyle { Color = c } : null,
        };

        UiNode Tab(Page p)
        {
            var on = p.Id == page;
            return new UiNode
            {
                Key = p.Id,
                Role = UiRole.Tab,
                Name = p.Title,
                States = new UiStates { Selected = on },
                AutoFocus = on,
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = t.Space[2],
                    Height = t.Size.FieldRow,
                    Padding = Edges.Symmetric(0.0, t.Space[2]),
                    Radius = t.Radius.Sm,
                    Color = on ? t.Color.Text.Primary : t.Color.Text.Secondary,
                    Background = on ? t.Color.State.Press : null,
                },
                Variants = new UiVariants
                {
                    Hover = new UiPaintStyle { Background = t.Color.State.Hover },
                    FocusVisible = EditorControls.FocusRing(t),
                },
                OnFocus = () => select(p.Id),
                OnClick = _ => select(p.Id),
                Children = [EditorControls.IconNode("icon", p.Icon, t.Size.Icon), Label(t.Type.Body, p.Title)],
            };
        }

        return Overlays.Modal(t, new ModalSpec(
            Key: key,
            Title: title,
            Dismissable: true,
            OnCancel: cancel,
            Children:
            [
                new UiNode
                {
                    Key = "frame",
                    Style = new UiStyle
                    {
                        Width = Math.Max(0.0, Math.Min(Width, windowWidth - 2.0 * Margin)),
                        Height = Math.Max(0.0, Math.Min(Height, windowHeight - 2.0 * Margin)),
                        FlexDirection = FlexDirection.Column,
                        Overflow = OverflowMode.Clip,
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "header",
                            Style = new UiStyle
                            {
                                FlexDirection = FlexDirection.Row,
                                AlignItems = AlignItems.Center,
                                Height = t.Space[12],
                                FlexShrink = 0.0,
                                Padding = new Edges(0.0, t.Space[2], 0.0, t.Space[5]),
                                Border = new UiBorder(new Sides(0.0, 0.0, t.Stroke.Hairline, 0.0), t.Color.Border.Subtle),
                            },
                            Children =
                            [
                                new UiNode { Key = "title", Style = new UiStyle { FlexGrow = 1.0 }, Children = [Label(t.Type.Title, title, t.Color.Text.Primary)] },
                                EditorControls.IconButton(t, new IconButtonSpec(
                                    Key: "close",
                                    Icon: IconName.Close,
                                    Tooltip: new UiTooltip(ctx.Messages.Get(I18nKeys.CommonClose), Shortcut: "Escape"),
                                    Size: 28.0,
                                    OnClick: _ => close())),
                            ],
                        },
                        new UiNode
                        {
                            Key = "body",
                            Style = new UiStyle { FlexDirection = FlexDirection.Row, FlexGrow = 1.0, MinHeight = 0.0 },
                            Children =
                            [
                                new UiNode
                                {
                                    Key = "pages",
                                    Role = UiRole.TabList,
                                    Name = title,
                                    Style = new UiStyle
                                    {
                                        Width = NavWidth,
                                        FlexShrink = 0.0,
                                        FlexDirection = FlexDirection.Column,
                                        Gap = 2.0,
                                        Padding = t.Space[2],
                                        Border = new UiBorder(new Sides(0.0, t.Stroke.Hairline, 0.0, 0.0), t.Color.Border.Subtle),
                                    },
                                    OnKeyDown = e =>
                                    {
                                        var by = e.Chord == "Down" ? 1 : e.Chord == "Up" ? -1 : 0;
                                        if (by == 0) return;
                                        e.Stop();
                                        var at = pages.TakeWhile(p => p.Id != page).Count();
                                        select(pages[(at + by + pages.Count) % pages.Count].Id);
                                    },
                                    Children = [.. pages.Select(Tab)],
                                },
                                new UiNode
                                {
                                    Key = page,
                                    Role = UiRole.Group,
                                    Name = pages.First(p => p.Id == page).Title,
                                    Style = new UiStyle
                                    {
                                        FlexGrow = 1.0,
                                        FlexBasis = 0.0,
                                        MinWidth = 0.0,
                                        FlexDirection = FlexDirection.Column,
                                        Gap = t.Space[3],
                                        Padding = Edges.Symmetric(t.Space[4], t.Space[6]),
                                        Overflow = scrolls ? OverflowMode.Scroll : OverflowMode.Clip,
                                        ScrollAxis = scrolls ? ScrollAxis.Y : null,
                                    },
                                    Children = content,
                                },
                            ],
                        },
                    ],
                },
            ]));
    }
}
