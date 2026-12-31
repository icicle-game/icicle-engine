using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor;

public enum WindowAction
{
    Minimize,
    Maximize,
    Restore,
    Close,
    StartMove,
    StartResize,
}

public enum WindowEdge
{
    N,
    S,
    E,
    W,
    Nw,
    Ne,
    Sw,
    Se,
}

public static class WindowControlNames
{
    public static string ToProtocolName(this WindowAction action) => action switch
    {
        WindowAction.Minimize => "minimize",
        WindowAction.Maximize => "maximize",
        WindowAction.Restore => "restore",
        WindowAction.Close => "close",
        WindowAction.StartMove => "start_move",
        WindowAction.StartResize => "start_resize",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    public static string ToProtocolName(this WindowEdge edge) => edge switch
    {
        WindowEdge.N => "n",
        WindowEdge.S => "s",
        WindowEdge.E => "e",
        WindowEdge.W => "w",
        WindowEdge.Nw => "nw",
        WindowEdge.Ne => "ne",
        WindowEdge.Sw => "sw",
        WindowEdge.Se => "se",
        _ => throw new ArgumentOutOfRangeException(nameof(edge), edge, null),
    };
}

public sealed record HeaderLayoutBadge(string Name, bool IsUser, bool Modified);

/// <param name="Players">How many play when Play starts next, null for a game for one.</param>
public sealed record HeaderViewModel(
    SceneHeaderSummary? Scene,
    PlayState Play,
    PlayClock Clock,
    bool? WindowMaximized,
    MenuButtonHandlers MainMenu,
    MenuButtonHandlers? ProjectMenu,
    Func<string, bool> HasCommand,
    Action<string, string> Run,
    HeaderLayoutBadge Layout,
    Action<string> OpenLayouts,
    Action<WindowAction> Control,
    bool IsStartScreen = false,
    int? Players = null);

public sealed record HeaderFit(double Width, Func<UiText, double>? Measure = null);

public readonly record struct HeaderYieldResult(bool PaletteIcon, bool LayoutIcon, double SceneMax, double ProjectMax);

/// <summary>Builds the top Editor header bar (menu, project/scene breadcrumbs, Play controls, layout switcher, window buttons) and borderless resize grips.</summary>
public static class HeaderView
{
    private const double EdgeThickness = 5.0;
    private const double CornerSize = 10.0;
    private const double LeftGap = 4.0;
    private const double NameButtonChrome = 34.0;
    private const double SlashWidth = 16.0;
    private const double DirtyDotWidth = 10.0;
    private const double SegmentWidth = 32.0;
    private const double ClockWidth = 160.0;
    private const double PlayersWidth = 56.0;
    private const double WindowButtonWidth = 46.0;
    private const double PaletteWidth = 240.0;
    private const double LayoutWidth = 112.0;

    /// <summary>Builds the 8 borderless window resize edge/corner grip nodes.</summary>
    public static IReadOnlyList<UiNode> WindowEdges(Action<WindowEdge> startResize)
    {
        ArgumentNullException.ThrowIfNull(startResize);
        WindowEdge[] edges =
        [
            WindowEdge.N, WindowEdge.S, WindowEdge.E, WindowEdge.W,
            WindowEdge.Nw, WindowEdge.Ne, WindowEdge.Sw, WindowEdge.Se,
        ];
        var nodes = new UiNode[edges.Length];
        for (var i = 0; i < edges.Length; i++)
        {
            var edge = edges[i];
            var isN = edge is WindowEdge.N or WindowEdge.Nw or WindowEdge.Ne;
            var isS = edge is WindowEdge.S or WindowEdge.Sw or WindowEdge.Se;
            var isW = edge is WindowEdge.W or WindowEdge.Nw or WindowEdge.Sw;
            var isE = edge is WindowEdge.E or WindowEdge.Ne or WindowEdge.Se;
            var hasV = isN || isS;
            var hasH = isW || isE;
            var cursor = edge switch
            {
                WindowEdge.N or WindowEdge.S => "ns-resize",
                WindowEdge.E or WindowEdge.W => "ew-resize",
                WindowEdge.Nw or WindowEdge.Se => "nwse-resize",
                _ => "nesw-resize",
            };
            nodes[i] = new UiNode
            {
                Key = $"resize-{edge.ToProtocolName()}",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Top = isN ? 0.0 : hasV ? null : CornerSize,
                    Bottom = isS ? 0.0 : hasV ? null : CornerSize,
                    Left = isW ? 0.0 : hasH ? null : CornerSize,
                    Right = isE ? 0.0 : hasH ? null : CornerSize,
                    Height = hasV ? (hasH ? CornerSize : EdgeThickness) : null,
                    Width = hasH ? (hasV ? CornerSize : EdgeThickness) : null,
                    Cursor = cursor,
                },
                OnPointerDown = e =>
                {
                    if (e.Button == 0) startResize(edge);
                },
            };
        }
        return nodes;
    }

    /// <summary>Determines responsive collapse thresholds for a header of <paramref name="width"/> logical pixels.</summary>
    /// <param name="hasPlayers">Whether the number of players is beside Play.</param>
    public static HeaderYieldResult Yield(double width, double startX, double projectWidth, double sceneWidth, bool hasPlayers = false)
    {
        var room = width / 2.0 - (3.0 * SegmentWidth) / 2.0 - 24.0 - startX - (hasPlayers ? PlayersWidth + 8.0 : 0.0);
        double Need(double projMax, double sceneMax) =>
            Math.Min(projectWidth, projMax) + Math.Min(sceneWidth, sceneMax) + 2.0 * NameButtonChrome + SlashWidth + DirtyDotWidth;
        var sceneMax = Need(200.0, 240.0) > room ? 120.0 : 240.0;
        var projectMax = Need(200.0, sceneMax) > room ? 120.0 : 200.0;
        return new HeaderYieldResult(width < 1440.0, width < 1200.0, sceneMax, projectMax);
    }

    // The logo has the same colors in every theme.
    private static readonly UiFill LogoTile = UiGradient.Linear(180.0, [new(0.0, new(0.345, 0.741, 0.969, 1.0)), new(1.0, new(0.102, 0.478, 0.824, 1.0))]);

    private static UiNode Logo(int size) => new()
    {
        Key = "logo",
        Style = new UiStyle { Width = size, Height = size, FlexShrink = 0, Radius = size * 60.0 / 256.0, Background = LogoTile },
        Children = [EditorControls.IconNode("brand", IconName.Brand, size, new UiStyle { Color = UiColor.White })],
    };

    public static UiNode Build(BuildContext ctx, HeaderViewModel view, HeaderFit fit)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(fit);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var controlH = t.Component.Header.Control;
        var measure = fit.Measure ?? (static _ => 0.0);

        UiNode HeaderButton(
            string key,
            string name,
            UiTooltip? tooltip,
            IReadOnlyList<UiNode> children,
            UiStyle? extraStyle = null,
            UiVariants? extraVariants = null,
            Action<UiPointerEvent>? onClick = null,
            MenuButtonHandlers? menuHandlers = null)
        {
            var look = EditorControls.ActionLook(t, tooltip ?? new UiTooltip(name), t.Color.Text.Secondary);
            var baseStyle = look.Style with
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexShrink = 0,
                Height = controlH,
                JustifyContent = JustifyContent.Center,
                Gap = 4.0,
                Radius = t.Radius.Sm,
            };
            var mergedVariants = extraVariants is null
                ? look.Variants
                : new UiVariants
                {
                    Hover = extraVariants.Hover ?? look.Variants.Hover,
                    Press = extraVariants.Press ?? look.Variants.Press,
                    FocusVisible = extraVariants.FocusVisible ?? look.Variants.FocusVisible,
                };
            return new UiNode
            {
                Key = key,
                Role = UiRole.Button,
                Name = name,
                Tooltip = tooltip,
                Focusable = false,
                States = look.States,
                Style = EditorControls.MergeStyle(baseStyle, extraStyle),
                Variants = mergedVariants,
                OnClick = menuHandlers?.OnClick ?? onClick,
                OnPointerDown = menuHandlers?.OnPointerDown,
                OnPointerMove = menuHandlers?.OnPointerMove,
                OnPointerUp = menuHandlers?.OnPointerUp,
                Children = children,
            };
        }

        UiNode IconCommand(string key, string commandId, IconName icon, string? overrideName = null)
        {
            var btn = EditorControls.IconButton(t, new IconButtonSpec(
                Key: key,
                Icon: icon,
                Tooltip: ctx.CommandTooltip(commandId),
                Size: controlH,
                Glyph: t.Size.IconToolbar,
                Focusable: false,
                OnClick: e => view.Run(commandId, e.NodeId)));
            return overrideName is null ? btn : btn with { Name = overrideName };
        }

        var chevron = EditorControls.IconNode("chevron-down", IconName.ChevronDown, t.Size.IconSm,
            new UiStyle { Color = t.Color.Text.Tertiary });

        var scene = view.Scene;
        var projectText = scene is null ? null : new UiText(scene.Project, EditorControls.TextStyleOf(t.Type.BodyStrong), Verbatim: true);
        var sceneText = scene is null ? null : new UiText(scene.Scene(msg), EditorControls.TextStyleOf(t.Type.Body), Verbatim: true);
        var fits = Yield(fit.Width, t.Size.Header + LeftGap,
            projectText is null ? 0.0 : measure(projectText),
            sceneText is null ? 0.0 : measure(sceneText),
            view.Players is not null);

        var leftKids = new List<UiNode>(3);
        if (view.IsStartScreen)
        {
            leftKids.Add(new UiNode
            {
                Key = "brand",
                Text = new UiText(msg.Get(I18nKeys.StartBrand), EditorControls.TextStyleOf(t.Type.BodyStrong)),
                Style = new UiStyle { Color = t.Color.Text.Primary },
            });
        }
        else if (scene is not null && projectText is not null && sceneText is not null)
        {
            var namedStyle = new UiStyle { Padding = Edges.Symmetric(0, 8), FlexShrink = 1, MinWidth = 0 };
            leftKids.Add(HeaderButton(
                "project",
                scene.Project,
                view.ProjectMenu is null ? new UiTooltip(msg.Get(I18nKeys.ShellProject), Reason: msg.Get(I18nKeys.CommandsNotYet)) : null,
                [
                    new UiNode { Key = "name", Text = projectText, Style = new UiStyle { MaxWidth = fits.ProjectMax, FlexShrink = 1, MinWidth = 0, Color = t.Color.Text.Primary } },
                    chevron,
                ],
                extraStyle: namedStyle,
                menuHandlers: view.ProjectMenu));
            leftKids.Add(new UiNode
            {
                Key = "slash",
                Text = new UiText(msg.Get(I18nKeys.ShellPathSeparator), EditorControls.TextStyleOf(t.Type.Body)),
                Style = new UiStyle { Padding = Edges.Symmetric(0, 4), Color = t.Color.Text.Tertiary, FlexShrink = 0 },
            });

            var sceneKids = new List<UiNode>(3)
            {
                new() { Key = "name", Text = sceneText, Style = new UiStyle { MaxWidth = fits.SceneMax, FlexShrink = 1, MinWidth = 0, Color = t.Color.Text.Primary } },
            };
            if (scene.Dirty)
            {
                sceneKids.Add(new UiNode
                {
                    Key = "dirty",
                    Style = new UiStyle { Width = 6, Height = 6, Radius = 3, FlexShrink = 0, Background = t.Color.Text.Secondary },
                });
            }
            sceneKids.Add(chevron);
            var openTip = ctx.CommandTooltip("scene.open");
            if (scene.Data.Count > 0) openTip = openTip with { Data = scene.Data };
            leftKids.Add(HeaderButton(
                "scene",
                msg.Format(I18nKeys.AssetsTyped, ("name", sceneText.PlainText), ("type", msg.Get(I18nKeys.AssetTypesIcicleScene))),
                openTip,
                sceneKids,
                extraStyle: namedStyle,
                onClick: e => view.Run("scene.open", e.NodeId)));
        }

        // Right controls.
        var paletteTip = ctx.CommandTooltip("palette.open");
        var keycap = paletteTip.Shortcut?.Replace("+", " ", StringComparison.Ordinal);
        UiNode paletteNode;
        if (fits.PaletteIcon)
        {
            paletteNode = IconCommand("palette", "palette.open", IconName.Search, msg.Get(I18nKeys.ShellSearchCommands));
        }
        else
        {
            var pkids = new List<UiNode>(3)
            {
                EditorControls.IconNode("search", IconName.Search, t.Size.IconSm, new UiStyle { Color = t.Color.Text.Tertiary }),
                new()
                {
                    Key = "placeholder",
                    Text = new UiText(msg.Get(I18nKeys.ShellSearchCommands), EditorControls.TextStyleOf(t.Type.Body)),
                    Style = new UiStyle { FlexGrow = 1, Color = t.Color.Text.Tertiary },
                },
            };
            if (keycap is not null)
            {
                pkids.Add(new UiNode
                {
                    Key = "keycap",
                    Text = new UiText(keycap, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: true),
                    Style = new UiStyle
                    {
                        Padding = Edges.Symmetric(0, 4),
                        Radius = t.Radius.Xs,
                        Color = t.Color.Text.Tertiary,
                        Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                    },
                });
            }
            paletteNode = HeaderButton(
                "palette",
                msg.Get(I18nKeys.ShellSearchCommands),
                paletteTip,
                pkids,
                extraStyle: new UiStyle
                {
                    Width = PaletteWidth,
                    Gap = 8,
                    Padding = new Edges(0, 4, 0, 8),
                    JustifyContent = JustifyContent.Start,
                    Background = t.Color.Surface.Input,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                },
                onClick: e => view.Run("palette.open", e.NodeId));
        }

        var layoutName = view.Layout.Modified
            ? msg.Format(I18nKeys.ShellLayoutModified, ("name", view.Layout.Name))
            : view.Layout.Name;
        var layoutText = new UiText(layoutName, EditorControls.TextStyleOf(t.Type.Body), Verbatim: view.Layout.IsUser && !view.Layout.Modified);
        var nameRoom = LayoutWidth - 16.0 - t.Size.Icon - t.Size.IconSm - 12.0;
        var cut = !fits.LayoutIcon && measure(layoutText) > nameRoom;
        var layoutKids = new List<UiNode>(3)
        {
            EditorControls.IconNode("layout", IconName.Layout, t.Size.Icon),
        };
        if (!fits.LayoutIcon)
        {
            layoutKids.Add(new UiNode
            {
                Key = "name",
                Text = layoutText,
                Style = new UiStyle { Color = t.Color.Text.Primary, FlexShrink = 1, MinWidth = 0 },
            });
            layoutKids.Add(chevron);
        }
        var layoutNode = HeaderButton(
            "layout",
            layoutName,
            new UiTooltip(msg.Get(I18nKeys.ShellLayout), Description: cut ? layoutName : null),
            layoutKids,
            extraStyle: fits.LayoutIcon
                ? new UiStyle { Width = controlH }
                : new UiStyle { Width = LayoutWidth, Padding = Edges.Symmetric(0, 8), Gap = 6, JustifyContent = JustifyContent.Start },
            onClick: e => view.OpenLayouts(e.NodeId));

        var rightKids = new List<UiNode>(4) { paletteNode };
        if (!view.IsStartScreen) rightKids.Add(layoutNode);
        rightKids.Add(new UiNode
        {
            Key = "view",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, FlexShrink = 0, Gap = 4 },
            Children =
            [
                IconCommand("theme", "view.theme", IconName.Theme),
                IconCommand("settings", "settings.open", IconName.Settings),
            ],
        });

        var maximized = view.WindowMaximized == true;
        if (view.WindowMaximized.HasValue)
        {
            UiNode WinBtn(string title, IconName ic, WindowAction action, bool danger = false) =>
                HeaderButton(
                    action.ToProtocolName(),
                    title,
                    new UiTooltip(title),
                    [EditorControls.IconNode(ic.ToKebabName(), ic, t.Size.Icon)],
                    extraStyle: new UiStyle { Width = WindowButtonWidth, Height = t.Size.Header, Radius = 0 },
                    extraVariants: danger
                        ? new UiVariants
                        {
                            Hover = new UiPaintStyle { Background = t.Color.Status.Danger, Color = t.Color.Text.OnAccent },
                            Press = new UiPaintStyle { Background = t.Color.Status.Danger, Color = t.Color.Text.OnAccent },
                        }
                        : null,
                    onClick: _ => view.Control(action));

            rightKids.Add(new UiNode
            {
                Key = "window",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, FlexShrink = 0 },
                Children =
                [
                    WinBtn(msg.Get(I18nKeys.ShellMinimize), IconName.WindowMinimize, WindowAction.Minimize),
                    maximized
                        ? WinBtn(msg.Get(I18nKeys.ShellRestore), IconName.WindowRestore, WindowAction.Restore)
                        : WinBtn(msg.Get(I18nKeys.ShellMaximize), IconName.WindowMaximize, WindowAction.Maximize),
                    WinBtn(msg.Get(I18nKeys.ShellClose), IconName.Close, WindowAction.Close, danger: true),
                ],
            });
        }

        var headerKids = new List<UiNode>(6)
        {
            HeaderButton(
                "main-menu",
                msg.Get(I18nKeys.ShellMainMenu),
                new UiTooltip(msg.Get(I18nKeys.ShellMainMenu), Shortcut: ctx.CommandTooltip("menu.open").Shortcut),
                [Logo(t.Size.IconToolbar)],
                extraStyle: new UiStyle { Width = t.Size.Header, Height = t.Size.Header, Radius = 0, Color = t.Color.Text.Primary },
                menuHandlers: view.MainMenu),
            new()
            {
                Key = "left",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Margin = new Edges(0, 0, 0, LeftGap), FlexShrink = 1, MinWidth = 0 },
                Children = leftKids,
            },
            new() { Key = "space", Style = new UiStyle { FlexGrow = 1 } },
            new()
            {
                Key = "right",
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    FlexShrink = 0,
                    Gap = 8,
                    Padding = new Edges(0, view.WindowMaximized.HasValue ? 0 : 8, 0, 0),
                },
                Children = rightKids,
            },
        };

        if (!view.IsStartScreen)
        {
            var running = view.Play == PlayState.Running;
            var paused = view.Play == PlayState.Paused;
            UiNode Segment(string commandId, IconName ic, UiColor? color = null, bool down = false)
            {
                var tip = ctx.CommandTooltip(commandId);
                return HeaderButton(
                    commandId,
                    tip.Title,
                    tip,
                    [EditorControls.IconNode(ic.ToKebabName(), ic, t.Size.Icon, color is { } c ? new UiStyle { Color = c } : null)],
                    extraStyle: new UiStyle { Width = SegmentWidth, Radius = 0, Background = down ? t.Color.State.Press : null },
                    onClick: e => view.Run(commandId, e.NodeId));
            }
            headerKids.Add(new UiNode
            {
                Key = "play",
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    FlexShrink = 0,
                    Position = PositionMode.Absolute,
                    Left = fit.Width / 2.0 - (3.0 * SegmentWidth) / 2.0,
                    Top = (t.Size.Header - controlH) / 2.0,
                    Radius = t.Radius.Sm,
                    Overflow = OverflowMode.Clip,
                    Background = running ? t.Color.Accent.Muted : paused ? t.Color.Status.WarningMuted : t.Component.Header.ControlBg,
                },
                Children =
                [
                    Segment("play.toggle", running ? IconName.Stop : IconName.Play, running ? t.Color.Accent.Base : null),
                    Segment("play.pause", IconName.Pause, paused ? t.Color.Status.Warning : null, paused),
                    Segment("play.step", IconName.Step),
                ],
            });

            if (view.Players is { } players)
            {
                var tip = ctx.CommandTooltip("play.players");
                headerKids.Add(HeaderButton(
                    "play.players",
                    tip.Title,
                    tip,
                    [
                        EditorControls.IconNode("icon", IconName.Avatar, t.Size.Icon),
                        new UiNode { Key = "count", Text = new UiText(msg.Formatters.Integer(players), EditorControls.TextStyleOf(t.Type.Body, ["tnum"])), Style = new UiStyle { Color = t.Color.Text.Primary } },
                        chevron,
                    ],
                    extraStyle: new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = fit.Width / 2.0 - (3.0 * SegmentWidth) / 2.0 - 8.0 - PlayersWidth,
                        Top = (t.Size.Header - controlH) / 2.0,
                        Width = PlayersWidth,
                    },
                    onClick: e => view.Run("play.players", e.NodeId)));
            }

            if (view.Play != PlayState.Stopped)
            {
                var clockText = running
                    ? msg.Format(I18nKeys.ShellPlaying, ("seconds", view.Clock.Time))
                    : msg.Format(I18nKeys.ShellPaused, ("frame", view.Clock.Frame));
                headerKids.Add(new UiNode
                {
                    Key = "play-clock",
                    Text = new UiText(clockText, EditorControls.TextStyleOf(t.Type.Body, ["tnum"])),
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = fit.Width / 2.0 + (3.0 * SegmentWidth) / 2.0 + 8.0,
                        Top = (t.Size.Header - t.Type.Body.LineHeight) / 2.0,
                        MaxWidth = ClockWidth,
                        Color = t.Color.Text.Secondary,
                    },
                });
            }
        }

        return new UiNode
        {
            Key = "header",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, FlexShrink = 0, Height = t.Size.Header },
            OnPointerDown = e =>
            {
                if (string.Equals(e.PressedId, e.NodeId, StringComparison.Ordinal) && e.Button == 0 && e.ClickCount == 2)
                    view.Control(maximized ? WindowAction.Restore : WindowAction.Maximize);
            },
            OnDrag = e =>
            {
                // Once: as the pointer gets far enough from where it was pressed.
                bool Far(double x, double y) => double.Hypot(x - e.StartX, y - e.StartY) > 3.0;
                if (e.Button == 0 && e.ClickCount < 2 && Far(e.X, e.Y) && !Far(e.X - e.Dx, e.Y - e.Dy)) view.Control(WindowAction.StartMove);
            },
            Children = headerKids,
        };
    }
}
