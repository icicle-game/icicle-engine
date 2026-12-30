using System.Globalization;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor;

public enum StartProblemLocation
{
    Form,
    List,
}

public sealed record StartProjectItem(string Id, string Name, string Hint, IconName Icon);

public sealed record StartRecentItem(string Path, string Shown, string Name, string When, bool Exists);

/// <param name="Reason">What the engine says is wrong.</param>
public sealed record StartProblem(string Text, StartProblemLocation At, string? Reason = null, StartRepair? Repair = null);

/// <summary>The button beside a <see cref="StartProblem"/> that opens the Project after all.</summary>
public sealed record StartRepair(string Label, Action Run);

public sealed record StartScreenViewModel(
    IReadOnlyList<StartProjectItem> Projects,
    string? Picked,
    bool Examples,
    string Name,
    string Location,
    StartProblem? Problem,
    IReadOnlyList<StartRecentItem> Recent,
    string? Hovered,
    string? OpenKeys,
    Action<string> Pick,
    Action<bool> ShowExamples,
    Action<string> SetName,
    Action<string> SetLocation,
    Action<string?> Hover,
    Action Browse,
    Action Create,
    Action Open,
    Action<string> OpenRecent,
    Action<string> Remove,
    Func<UiText, double>? Measure = null);

/// <summary>Builds the no-project Start Screen with the Project Templates, the Examples and the Recent Projects.</summary>
public static class StartScreenView
{
    private const double NewWidth = 320.0;
    private const double RecentWidth = 520.0;
    private const double ColumnGap = 40.0;
    private const double TopSpacer = 96.0;
    private const double MinTopSpacer = 16.0;
    private const double RingPad = 4.0;
    private const double ProjectRowHeight = 44.0;
    private const double ProjectGap = 4.0;
    // Six rows and the edge of a seventh, whichever list is shown, so that the form below does not move.
    private const double ProjectListHeight = 6.0 * (ProjectRowHeight + ProjectGap) + 2.0 * RingPad + 12.0;
    private const double RecentRowHeight = 40.0;
    private const double LabelWidth = 64.0;

    /// <summary>Shortens <paramref name="text"/> in its middle with <c>…</c> to fit inside <paramref name="maxWidth"/>, keeping slightly more tail.</summary>
    public static string MiddleEllipsis(string text, double maxWidth, Func<string, double> measure)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(measure);
        if (measure(text) <= maxWidth || text.Length == 0) return text;
        string Cut(int kept)
        {
            var head = (int)Math.Floor(kept * 0.4);
            var tail = kept - head;
            return $"{text[..head]}…{text[(text.Length - tail)..]}";
        }
        var lo = 0;
        var hi = text.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (measure(Cut(mid)) <= maxWidth) lo = mid;
            else hi = mid - 1;
        }
        return Cut(lo);
    }

    public static UiNode Build(BuildContext ctx, StartScreenViewModel view)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(view);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var ring = EditorControls.FocusRing(t);

        UiNode Label(string key, string content, TypeToken token, UiColor color, UiStyle? extra = null) =>
            new()
            {
                Key = key,
                Text = new UiText(content, EditorControls.TextStyleOf(token)),
                Style = EditorControls.MergeStyle(new UiStyle { Color = color, FlexShrink = 0 }, extra),
            };

        UiNode Data(string key, string content, TypeToken token, UiColor color, UiStyle? extra = null) =>
            new()
            {
                Key = key,
                Text = new UiText(content, EditorControls.TextStyleOf(token), Verbatim: true),
                Style = EditorControls.MergeStyle(new UiStyle { Color = color, MinWidth = 0 }, extra),
            };

        UiNode Entry(string key, string name, string value, Action<string> onChange) =>
            new()
            {
                Key = key,
                Role = UiRole.Textbox,
                Name = name,
                TextInput = new UiTextInput
                {
                    Value = value,
                    Style = EditorControls.TextStyleOf(t.Type.Body),
                    SelectionColor = t.Color.Selection.Focused,
                    OnChange = onChange,
                },
                Style = new UiStyle
                {
                    Height = 24,
                    FlexGrow = 1,
                    FlexBasis = 0,
                    MinWidth = 0,
                    Padding = Edges.Symmetric(0, 8),
                    AlignItems = AlignItems.Center,
                    Radius = t.Radius.Sm,
                    Color = t.Color.Text.Primary,
                    Background = t.Color.Surface.Input,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                },
                Variants = new UiVariants
                {
                    Hover = new UiPaintStyle { Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Strong) },
                    FocusVisible = ring,
                },
            };

        UiNode Field(string key, string name, UiNode control, UiNode? trailing = null)
        {
            var kids = new List<UiNode>(3)
            {
                Label("label", name, t.Type.Body, t.Color.Text.Secondary, new UiStyle { Width = LabelWidth }),
                control,
            };
            if (trailing is not null) kids.Add(trailing);
            return new UiNode
            {
                Key = key,
                Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 8, Height = 28 },
                Children = kids,
            };
        }

        UiNode? ProblemNode(StartProblemLocation at) =>
            view.Problem is { } p && p.At == at
                ? new UiNode
                {
                    Key = "problem",
                    Style = new UiStyle { FlexDirection = FlexDirection.Column, AlignItems = AlignItems.Start, Gap = 6, Margin = new Edges(12, 0, 0, 0), FlexShrink = 0 },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "what",
                            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 6 },
                            Children =
                            [
                                EditorControls.IconNode("icon", IconName.Warning, 14, new UiStyle { Color = t.Color.Status.Warning }),
                                Data("text", p.Text, t.Type.Body, t.Color.Status.Warning, new UiStyle { FlexShrink = 1 }),
                            ],
                        },
                        .. p.Reason is { } reason ? (UiNode[])[new UiNode
                        {
                            Key = "reason",
                            Text = new UiText(reason, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true, Wrap: TextWrap.Word, MaxLines: 10),
                            Style = new UiStyle { Color = t.Color.Text.Secondary, MinWidth = 0 },
                        }] : [],
                        .. p.Repair is { } repair ? (UiNode[])[EditorControls.Button(t, new ButtonSpec("repair", repair.Label, _ => repair.Run(), ButtonVariant.Primary, Height: 24))] : [],
                    ],
                }
                : null;

        var cards = view.Projects.Select(project =>
        {
            var picked = string.Equals(project.Id, view.Picked, StringComparison.Ordinal);
            UiNode[] textKids =
            [
                Label("name", project.Name, t.Type.BodyStrong, t.Color.Text.Primary),
                Label("hint", project.Hint, t.Type.Caption, picked ? t.Color.Text.Secondary : t.Color.Text.Tertiary),
            ];
            return new UiNode
            {
                Key = project.Id,
                Role = UiRole.Button,
                Name = project.Name,
                States = new UiStates { Selected = picked },
                OnClick = _ => view.Pick(project.Id),
                Style = new UiStyle
                {
                    Height = ProjectRowHeight,
                    FlexShrink = 0,
                    Padding = Edges.Symmetric(0, 12),
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 12,
                    Radius = t.Radius.Md,
                    Color = picked ? t.Color.Accent.Base : t.Color.Text.Secondary,
                    Background = picked ? t.Color.Accent.Muted : t.Color.Surface.Raised,
                    Border = new UiBorder(t.Stroke.Hairline, picked ? t.Color.Accent.Base : t.Color.Border.Subtle),
                },
                Variants = new UiVariants
                {
                    Hover = picked ? null : new UiPaintStyle { Background = t.Color.State.Hover },
                    FocusVisible = ring,
                },
                Children =
                [
                    EditorControls.IconNode("icon", project.Icon, 20),
                    new UiNode
                    {
                        Key = "text",
                        Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = 2, MinWidth = 0, FlexShrink = 1 },
                        Children = textKids,
                    },
                ],
            };
        }).ToArray();

        var newKids = new List<UiNode>(5)
        {
            new()
            {
                Key = "title",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Margin = new Edges(0, 0, 12, 0), FlexShrink = 0 },
                Children =
                [
                    Label("heading", msg.Get(I18nKeys.StartNewProject), t.Type.Heading, t.Color.Text.Primary, new UiStyle { FlexGrow = 1 }),
                    EditorControls.Segmented(t, new SegmentedSpec(
                        "from",
                        msg.Get(I18nKeys.StartNewProject),
                        view.Examples ? "examples" : "templates",
                        [new("templates", msg.Get(I18nKeys.StartTemplates)), new("examples", msg.Get(I18nKeys.StartExamples))],
                        shown => view.ShowExamples(shown == "examples"))),
                ],
            },
            new()
            {
                Key = "projects",
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Column,
                    Gap = ProjectGap,
                    Height = ProjectListHeight,
                    Margin = new Edges(-RingPad, -RingPad, 16 - RingPad, -RingPad),
                    Padding = RingPad,
                    MinHeight = ProjectRowHeight,
                    FlexShrink = 1,
                    Overflow = OverflowMode.Scroll,
                    ScrollAxis = ScrollAxis.Y,
                },
                Children = cards,
            },
            new()
            {
                Key = "fields",
                Style = new UiStyle { FlexDirection = FlexDirection.Column, Gap = 8, FlexShrink = 0 },
                Children =
                [
                    Field("name", msg.Get(I18nKeys.StartName), Entry("input", msg.Get(I18nKeys.StartName), view.Name, view.SetName)),
                    Field("location", msg.Get(I18nKeys.StartLocation), Entry("input", msg.Get(I18nKeys.StartLocation), view.Location, view.SetLocation),
                        EditorControls.Button(t, new ButtonSpec("browse", msg.Get(I18nKeys.StartBrowse), _ => view.Browse(), Height: 24))),
                ],
            },
        };
        if (ProblemNode(StartProblemLocation.Form) is { } formProb) newKids.Add(formProb);
        newKids.Add(new UiNode
        {
            Key = "actions",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, JustifyContent = JustifyContent.End, Margin = new Edges(16, 0, 0, 0), FlexShrink = 0 },
            Children = [EditorControls.Button(t, new ButtonSpec("create", msg.Get(I18nKeys.StartCreate), _ => view.Create(), ButtonVariant.Primary, Height: 24))],
        });

        var recentRows = new List<UiNode>();
        var openKids = new List<UiNode>(3)
        {
            EditorControls.IconNode("icon", IconName.FolderOpen, 16),
            Label("label", msg.Get(I18nKeys.StartOpen), t.Type.Body, t.Color.Text.Primary),
        };
        if (view.OpenKeys is not null)
            openKids.Add(Data("keys", view.OpenKeys, t.Type.Caption, t.Color.Text.Tertiary));

        recentRows.Add(new UiNode
        {
            Key = "title",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Margin = new Edges(0, 0, 12, 0), FlexShrink = 0 },
            Children =
            [
                Label("heading", msg.Get(I18nKeys.StartRecentProjects), t.Type.Heading, t.Color.Text.Primary, new UiStyle { FlexGrow = 1 }),
                new UiNode
                {
                    Key = "open",
                    Role = UiRole.Button,
                    Name = msg.Get(I18nKeys.StartOpen),
                    OnClick = _ => view.Open(),
                    Style = new UiStyle
                    {
                        Height = 20,
                        Padding = Edges.Symmetric(0, 4),
                        Margin = new Edges(0, -4, 0, 0),
                        Gap = 6,
                        Radius = t.Radius.Sm,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Color = t.Color.Text.Secondary,
                    },
                    Variants = new UiVariants { Hover = new UiPaintStyle { Background = t.Color.State.Hover }, FocusVisible = ring },
                    Children = openKids,
                },
            ],
        });

        if (view.Recent.Count == 0)
        {
            recentRows.Add(Label("empty", msg.Get(I18nKeys.StartNoRecentProjects), t.Type.Body, t.Color.Text.Tertiary, new UiStyle { Height = RecentRowHeight }));
        }
        else
        {
            for (var i = 0; i < view.Recent.Count; i++)
            {
                var p = view.Recent[i];
                var isHovered = string.Equals(view.Hovered, p.Path, StringComparison.Ordinal);
                var removeBtn = Label("remove", msg.Get(I18nKeys.StartRemove), t.Type.Body, t.Color.Text.Secondary) with
                {
                    Role = UiRole.Button,
                    Name = msg.Get(I18nKeys.StartRemove),
                    OnClick = _ => view.Remove(p.Path),
                    Variants = new UiVariants { Hover = new UiPaintStyle { Color = t.Color.Text.Primary }, FocusVisible = ring },
                };
                double MeasureBody(string s, bool verbatim = false) =>
                    view.Measure?.Invoke(new UiText(s, EditorControls.TextStyleOf(t.Type.Body), Verbatim: verbatim)) ?? 0.0;
                var trailing = p.Exists
                    ? MeasureBody(isHovered ? msg.Get(I18nKeys.StartRemove) : p.When)
                    : 14.0 + 6.0 + MeasureBody(msg.Get(I18nKeys.StartNotFound)) + 12.0 + MeasureBody(msg.Get(I18nKeys.StartRemove));
                var room = RecentWidth - 16.0 - 120.0 - 36.0 - trailing;
                var shownPath = view.Measure is not null ? MiddleEllipsis(p.Shown, room, s => MeasureBody(s, verbatim: true)) : p.Shown;
                var pathNode = Data("path", shownPath, t.Type.Body, t.Color.Text.Tertiary,
                    new UiStyle { FlexGrow = 1, FlexShrink = 1, FlexBasis = 0 });

                var rowKids = new List<UiNode>(5)
                {
                    EditorControls.IconNode("icon", IconName.Folder, 16, new UiStyle { Color = t.Color.Text.Secondary }),
                    Data("name", p.Name, t.Type.Body, t.Color.Text.Primary, new UiStyle { Width = 120, FlexShrink = 0 }),
                };
                if (p.Exists)
                {
                    rowKids.Add(pathNode);
                    rowKids.Add(isHovered
                        ? removeBtn
                        : Data("when", p.When, t.Type.Body, t.Color.Text.Tertiary, new UiStyle { FlexShrink = 0 }));
                }
                else
                {
                    rowKids.Add(new UiNode
                    {
                        Key = "missing",
                        Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 6, FlexShrink = 0 },
                        Children =
                        [
                            EditorControls.IconNode("icon", IconName.Warning, 14, new UiStyle { Color = t.Color.Status.Warning }),
                            Label("text", msg.Get(I18nKeys.StartNotFound), t.Type.Body, t.Color.Status.Warning),
                        ],
                    });
                    rowKids.Add(pathNode);
                    rowKids.Add(removeBtn);
                }

                recentRows.Add(new UiNode
                {
                    Key = string.Create(CultureInfo.InvariantCulture, $"row-{i}"),
                    Role = UiRole.Button,
                    Name = p.Name,
                    OnClick = p.Exists ? _ => view.OpenRecent(p.Path) : null,
                    OnPointerEnter = () => view.Hover(p.Path),
                    OnPointerLeave = () => view.Hover(null),
                    Style = new UiStyle
                    {
                        Height = RecentRowHeight,
                        FlexShrink = 0,
                        Margin = Edges.Symmetric(0, -8),
                        Padding = Edges.Symmetric(0, 8),
                        Gap = 12,
                        Radius = t.Radius.Sm,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Background = isHovered ? t.Color.State.Hover : null,
                    },
                    Variants = new UiVariants { FocusVisible = ring },
                    Children = rowKids,
                });
            }
        }
        if (ProblemNode(StartProblemLocation.List) is { } listProb) recentRows.Add(listProb);

        return new UiNode
        {
            Key = "start",
            Style = new UiStyle
            {
                FlexGrow = 1,
                FlexBasis = 0,
                MinHeight = 0,
                Margin = new Edges(0, t.Size.Island.Gap, t.Size.Island.Gap, t.Size.Island.Gap),
                Padding = new Edges(0, 0, 16, 0),
                FlexDirection = FlexDirection.Column,
                AlignItems = AlignItems.Center,
                Radius = t.Size.Island.Radius,
                Overflow = OverflowMode.Clip,
                Background = t.Color.Surface.Panel,
            },
            Children =
            [
                new UiNode { Key = "top", Style = new UiStyle { Height = TopSpacer, MinHeight = MinTopSpacer, FlexShrink = 1000 } },
                new UiNode
                {
                    Key = "columns",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = ColumnGap, AlignItems = AlignItems.Stretch, MinHeight = 0, FlexShrink = 1 },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "new",
                            Style = new UiStyle { FlexDirection = FlexDirection.Column, Width = NewWidth, FlexShrink = 0 },
                            Children = newKids,
                        },
                        new UiNode
                        {
                            Key = "recent",
                            Style = new UiStyle
                            {
                                FlexDirection = FlexDirection.Column,
                                Width = RecentWidth + 16,
                                Margin = Edges.Symmetric(-RingPad, -8),
                                Padding = Edges.Symmetric(RingPad, 8),
                                FlexShrink = 0,
                                Overflow = OverflowMode.Scroll,
                                ScrollAxis = ScrollAxis.Y,
                            },
                            Children = recentRows,
                        },
                    ],
                },
            ],
        };
    }
}
