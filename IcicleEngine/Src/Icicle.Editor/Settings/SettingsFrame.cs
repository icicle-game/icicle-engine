using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Settings;

/// <summary>The window that the Settings of the Editor and those of a Project show their pages in: a title, the list of pages, and the open page under its own title.</summary>
internal static class SettingsFrame
{
    private const double Width = 880.0;
    private const double Height = 640.0;
    private const double Margin = 16.0;
    private const double NavWidth = 200.0;

    /// <param name="Hint">What the page is about, in one line under its title.</param>
    /// <param name="Group">The heading in the list of pages over this one and those of the same group after it.</param>
    /// <param name="Verbatim">Whether the title and the hint are in no language, such as an id.</param>
    internal sealed record Page(string Id, string Title, IconName Icon, string? Hint = null, string? Group = null, bool Verbatim = false);

    /// <summary>Rows that belong together, under a heading when the page has more than one such group.</summary>
    public static UiNode Section(DesignTokens t, string key, string? title, params IReadOnlyList<UiNode> rows)
    {
        if (title is null) return EditorControls.Card(t, key, rows);
        return new UiNode
        {
            Key = key,
            Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = t.Space[2], FlexShrink = 0.0 },
            Children =
            [
                new UiNode { Key = "title", Text = new UiText(title, EditorControls.TextStyleOf(t.Type.Heading), MaxLines: 1), Style = new UiStyle { Color = t.Color.Text.Primary, MinWidth = 0.0 } },
                EditorControls.Card(t, "card", rows),
            ],
        };
    }

    /// <param name="status">What goes on, at a fixed place beside the title of the window.</param>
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
        UiNode? status = null,
        bool scrolls = true)
    {
        var t = ctx.Tokens;
        var windowWidth = tree is { Width: > 0.0 } ? tree.Width : Width;
        var windowHeight = tree is { Height: > 0.0 } ? tree.Height : Height;
        var open = pages.First(p => p.Id == page);
        UiNode Label(string key, TypeToken type, string text, UiColor? color = null, bool verbatim = false) => new()
        {
            Key = key,
            Text = new UiText(text, EditorControls.TextStyleOf(type), Verbatim: verbatim, MaxLines: 1),
            Style = new UiStyle { Color = color, MinWidth = 0.0 },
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
                Children = [EditorControls.IconNode("icon", p.Icon, t.Size.Icon), Label("label", t.Type.Body, p.Title, verbatim: p.Verbatim)],
            };
        }

        IEnumerable<UiNode> Tabs()
        {
            string? group = null;
            foreach (var p in pages)
            {
                if (p.Group is { } next && next != group)
                {
                    yield return Label($"group-{next}", t.Type.Caption, next, t.Color.Text.Tertiary) with
                    {
                        Style = new UiStyle { Color = t.Color.Text.Tertiary, MinWidth = 0.0, Padding = new Edges(t.Space[3], t.Space[2], t.Space[1], t.Space[2]) },
                    };
                }
                group = p.Group;
                yield return Tab(p);
            }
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
                                Gap = t.Space[3],
                                Padding = new Edges(0.0, t.Space[2], 0.0, t.Space[5]),
                                Border = new UiBorder(new Sides(0.0, 0.0, t.Stroke.Hairline, 0.0), t.Color.Border.Subtle),
                            },
                            Children =
                            [
                                new UiNode { Key = "title", Style = new UiStyle { FlexGrow = 1.0 }, Children = [Label("label", t.Type.Title, title, t.Color.Text.Primary)] },
                                .. status is null ? (UiNode[])[] : [status],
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
                                    Children = [.. Tabs()],
                                },
                                new UiNode
                                {
                                    Key = page,
                                    Role = UiRole.Group,
                                    Name = open.Title,
                                    Style = new UiStyle
                                    {
                                        FlexGrow = 1.0,
                                        FlexBasis = 0.0,
                                        MinWidth = 0.0,
                                        FlexDirection = FlexDirection.Column,
                                    },
                                    Children =
                                    [
                                        new UiNode
                                        {
                                            Key = "head",
                                            Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = 2.0, FlexShrink = 0.0, Padding = new Edges(t.Space[4], t.Space[6], t.Space[3], t.Space[6]) },
                                            Children =
                                            [
                                                Label("title", t.Type.Title, open.Title, t.Color.Text.Primary, open.Verbatim),
                                                .. open.Hint is { } hint ? (UiNode[])[Label("hint", t.Type.Caption, hint, t.Color.Text.Secondary, open.Verbatim)] : [],
                                            ],
                                        },
                                        new UiNode
                                        {
                                            Key = "content",
                                            Style = new UiStyle
                                            {
                                                FlexGrow = 1.0,
                                                FlexBasis = 0.0,
                                                MinHeight = 0.0,
                                                FlexDirection = FlexDirection.Column,
                                                Gap = t.Space[4],
                                                Padding = new Edges(0.0, t.Space[6], t.Space[4], t.Space[6]),
                                                Overflow = scrolls ? OverflowMode.Scroll : OverflowMode.Clip,
                                                ScrollAxis = scrolls ? ScrollAxis.Y : null,
                                            },
                                            Children = content,
                                        },
                                    ],
                                },
                            ],
                        },
                    ],
                },
            ]));
    }
}
