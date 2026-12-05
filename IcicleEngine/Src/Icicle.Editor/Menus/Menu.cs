using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Menus;

/// <summary>One item in a menu: separator, command invocation, or nested submenu.</summary>
public abstract record MenuEntry
{
    public static readonly MenuEntry Separator = new MenuSeparator();
}

public sealed record MenuSeparator : MenuEntry;

public sealed record MenuCommand(
    string Command,
    JsonNode? Args = null,
    string? Key = null,
    Func<MessageCatalog, string>? Label = null,
    IconName? Icon = null,
    Func<bool>? Checked = null,
    bool Keyless = false,
    Func<MessageCatalog, string>? DisabledReason = null) : MenuEntry;

public sealed record MenuSubmenu(
    string Submenu,
    Func<MessageCatalog, string> Title,
    IReadOnlyList<MenuEntry> Items) : MenuEntry;

public sealed record MenuSpec(
    IReadOnlyList<MenuEntry> Entries,
    UiAnchorTarget Anchor,
    bool Keyboard,
    CommandSource Source = CommandSource.Menu,
    IReadOnlyList<string>? Path = null,
    string? Active = null);

public sealed record MenuButtonHandlers(
    Action<UiPointerEvent> OnClick,
    Action<UiPointerEvent> OnPointerDown,
    Action<UiPointerEvent> OnPointerMove,
    Action<UiPointerEvent> OnPointerUp);

public interface IMenuHost
{
    EditorCommandRegistry Registry { get; }
    ImmutableArray<string> KeysOf(EditorCommand command);
    void Rebuild();
    void Focus(string id);
    string? Pick(double x, double y);
    double Now();
    void Fade(string id, bool open);
}

public interface IMenuController
{
    void Open(MenuSpec spec);
    void Close();
    string? Popup { get; }
    void Context(IReadOnlyList<MenuEntry> entries, double x, double y, bool keyboard = false);
    MenuButtonHandlers Button(Func<IReadOnlyList<MenuEntry>> entries);
    void Frame();
    IReadOnlyList<UiNode> Nodes(BuildContext ctx);
}

/// <summary>
/// Manages hierarchical popup menus, submenus with safe-triangle hover intents, context menus,
/// drag-to-select menu buttons, and exit fade portals. One chain is open at a time.
/// </summary>
public sealed class Menus : IMenuController
{
    private abstract record Line(string Key);
    private sealed record SepLine(string Key) : Line(Key);
    private sealed record CmdLine(string Key, MenuCommand Entry, EditorCommand Command) : Line(Key);
    private sealed record SubLine(string Key, MenuSubmenu Entry, IReadOnlyList<Line> Lines) : Line(Key);

    private sealed class Level(IReadOnlyList<Line> lines, string? highlight, string? focus)
    {
        public IReadOnlyList<Line> Lines { get; } = lines;
        public string? Highlight { get; set; } = highlight;
        public string? Focus { get; set; } = focus;
    }

    private readonly IMenuHost _host;
    private (MenuSpec Spec, List<Level> Levels)? _chain;
    private readonly List<(UiNode Node, double Until)> _leaving = [];
    private List<UiNode> _built = [];
    private double _exitMs;
    private double _dragSelectMs = 300.0;
    private (double X, double Y, double At)? _pressed;

    public Menus(IMenuHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public static string MenuId(int level) =>
        string.Create(CultureInfo.InvariantCulture, $"shell/menu-{level}");

    public string? Popup => _chain.HasValue ? "menu" : null;

    /// <summary>Opens a menu chain, closing any previous one; throws if a <see cref="MenuSpec.Path"/> segment is missing.</summary>
    public void Open(MenuSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var rootLines = FilterLines(spec.Entries, _host.Registry);
        var root = MakeLevel(rootLines, spec.Keyboard, spec.Active);
        var levels = new List<Level> { root };

        if (spec.Path is not null)
        {
            foreach (var key in spec.Path)
            {
                var parent = levels[^1];
                var found = parent.Lines.OfType<SubLine>().FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException($"No submenu \"{key}\" in this menu.");
                parent.Highlight = key;
                parent.Focus = null;
                levels.Add(MakeLevel(found.Lines, keyboard: true));
            }
        }

        CloseFrom(0);
        if (root.Lines.Count == 0) return;
        _chain = (spec, levels);
        _host.Rebuild();
    }

    public void Close() => CloseFrom(0);

    public void Context(IReadOnlyList<MenuEntry> entries, double x, double y, bool keyboard = false) =>
        Open(new MenuSpec(entries, (x, y), keyboard, CommandSource.ContextMenu));

    public void Context(IReadOnlyList<MenuEntry> entries, UiPointerEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Context(entries, e.X, e.Y, e.Keyboard);
    }

    public MenuButtonHandlers Button(Func<IReadOnlyList<MenuEntry>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        void OpenBelow(string anchor, bool keyboard) =>
            Open(new MenuSpec(entries(), anchor, keyboard, CommandSource.Menu));

        return new MenuButtonHandlers(
            OnClick: e =>
            {
                if (e.Keyboard) OpenBelow(e.NodeId, true);
            },
            OnPointerDown: e =>
            {
                if (e.Button != 0) return;
                _pressed = (e.X, e.Y, _host.Now());
                OpenBelow(e.NodeId, false);
            },
            OnPointerMove: e =>
            {
                if (!_pressed.HasValue) return;
                var found = ItemAt(_host.Pick(e.X, e.Y));
                if (found is { } item)
                    _host.Focus($"{MenuId(item.Level)}/{item.Line.Key}");
            },
            OnPointerUp: e =>
            {
                var from = _pressed;
                _pressed = null;
                if (from is not { } start) return;
                var held = double.Hypot(e.X - start.X, e.Y - start.Y) > 4.0 || _host.Now() - start.At > _dragSelectMs;
                var found = held ? ItemAt(_host.Pick(e.X, e.Y)) : null;
                if (found is { } item)
                    Activate(item.Level, item.Line, keyboard: false);
            });
    }

    public void Frame()
    {
        var now = _host.Now();
        var removed = _leaving.RemoveAll(l => l.Until <= now);
        if (removed > 0) _host.Rebuild();
    }

    public IReadOnlyList<UiNode> Nodes(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        _exitMs = ctx.Tokens.Motion.Exit.DurationMs;
        _dragSelectMs = ctx.Tokens.Motion.Delay.MenuDragSelect;

        _built = [];
        if (_chain is { } current)
        {
            for (var n = 0; n < current.Levels.Count; n++)
            {
                _host.Fade(MenuId(n), true);
                _built.Add(BuildLevelNode(ctx, n, current.Levels[n], current.Spec));
            }
        }

        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in _built)
        {
            if (b.Key is not null) activeKeys.Add(b.Key);
        }

        var result = new List<UiNode>(_leaving.Count + _built.Count);
        foreach (var (node, _) in _leaving)
        {
            if (node.Key is null || !activeKeys.Contains(node.Key))
                result.Add(node);
        }
        result.AddRange(_built);
        return result;
    }

    private static List<Line> FilterLines(IReadOnlyList<MenuEntry> entries, EditorCommandRegistry registry)
    {
        var lines = new List<Line>(entries.Count);
        foreach (var entry in entries)
        {
            switch (entry)
            {
                case MenuSeparator:
                    if (lines.Count > 0 && lines[^1] is not SepLine)
                        lines.Add(new SepLine(string.Create(CultureInfo.InvariantCulture, $"-{lines.Count}")));
                    break;
                case MenuSubmenu sub:
                    var inner = FilterLines(sub.Items, registry);
                    if (inner.Count > 0)
                        lines.Add(new SubLine(sub.Submenu, sub, inner));
                    break;
                case MenuCommand cmd:
                    var registered = registry.Get(cmd.Command);
                    if (registered is not null)
                        lines.Add(new CmdLine(cmd.Key ?? cmd.Command, cmd, registered));
                    break;
            }
        }
        if (lines.Count > 0 && lines[^1] is SepLine)
            lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static Level MakeLevel(IReadOnlyList<Line> lines, bool keyboard, string? active = null)
    {
        var first = active ?? (keyboard ? lines.FirstOrDefault(static l => l is not SepLine)?.Key : null);
        return new Level(lines, first, first);
    }

    private void CloseFrom(int n)
    {
        if (_chain is not { } current) return;
        var now = _host.Now();
        for (var i = n; i < _built.Count; i++)
        {
            _host.Fade(MenuId(i), false);
            _leaving.Add((_built[i] with
            {
                PointerEvents = UiPointerEvents.None,
                AutoFocus = false,
                Portal = new UiPortal(UiLayer.Overlay),
            }, now + _exitMs));
        }
        if (n < _built.Count)
            _built.RemoveRange(n, _built.Count - n);
        if (n < current.Levels.Count)
            current.Levels.RemoveRange(n, current.Levels.Count - n);
        if (n == 0)
            _chain = null;
        _host.Rebuild();
    }

    private void OpenSubmenu(int n, SubLine sub, bool keyboard)
    {
        if (_chain is not { } current || n >= current.Levels.Count) return;
        var level = current.Levels[n];
        if (n + 1 < current.Levels.Count && string.Equals(level.Highlight, sub.Key, StringComparison.Ordinal))
        {
            var first = current.Levels[n + 1].Lines.FirstOrDefault(static l => l is not SepLine);
            if (keyboard && first is not null)
                _host.Focus($"{MenuId(n + 1)}/{first.Key}");
            return;
        }
        level.Highlight = sub.Key;
        CloseFrom(n + 1);
        current.Levels.Add(MakeLevel(sub.Lines, keyboard));
        _host.Rebuild();
    }

    private void Activate(int n, Line line, bool keyboard)
    {
        if (_chain is not { } current || line is SepLine) return;
        if (line is SubLine sub)
        {
            OpenSubmenu(n, sub, keyboard);
            return;
        }
        var cmd = (CmdLine)line;
        var ctx = _host.Registry.CreateContext(current.Spec.Source, interactive: true);
        if ((cmd.Entry.DisabledReason ?? cmd.Command.Enabled?.Invoke(ctx)) is not null) return;
        var source = current.Spec.Source;
        CloseFrom(0);
        EditorAsync.Track(_host.Registry.RunAsync(cmd.Command.Id, cmd.Entry.Args, source, interactive: true), $"cmd:{cmd.Command.Id}");
    }

    private (int Level, Line Line)? ItemAt(string? id)
    {
        if (id is null || _chain is not { } current) return null;
        for (var n = 0; n < current.Levels.Count; n++)
        {
            var prefix = $"{MenuId(n)}/";
            if (!id.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = id[prefix.Length..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            var key = slash < 0 ? rest : rest[..slash];
            var line = current.Levels[n].Lines.FirstOrDefault(l => string.Equals(l.Key, key, StringComparison.Ordinal));
            if (line is not null) return (n, line);
        }
        return null;
    }

    private UiNode BuildLevelNode(BuildContext ctx, int n, Level level, MenuSpec spec)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var cmdCtx = _host.Registry.CreateContext(spec.Source, interactive: true);
        var hasSubOpen = _chain is { } ch && n + 1 < ch.Levels.Count;
        var hasIconSlot = level.Lines.OfType<CmdLine>().Any(static l =>
            l.Command.Icon.HasValue || l.Entry.Icon.HasValue || l.Command.Checked is not null || l.Entry.Checked is not null);
        var captionStyle = EditorControls.TextStyleOf(t.Type.Caption);

        var children = new UiNode[level.Lines.Count];
        for (var i = 0; i < level.Lines.Count; i++)
        {
            var line = level.Lines[i];
            if (line is SepLine)
            {
                children[i] = new UiNode
                {
                    Key = line.Key,
                    Role = UiRole.Separator,
                    Style = new UiStyle { Height = t.Space[2], FlexShrink = 0, JustifyContent = JustifyContent.Center },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "rule",
                            Style = new UiStyle { Height = t.Stroke.Hairline, Background = t.Color.Border.Subtle },
                        },
                    ],
                };
                continue;
            }

            var id = $"{MenuId(n)}/{line.Key}";
            var isHighlighted = string.Equals(level.Highlight, line.Key, StringComparison.Ordinal);
            var isSub = line is SubLine;
            var subOpened = isSub && hasSubOpen && isHighlighted;

            string label;
            IconName? glyph = null;
            string? disabled = null;
            var isChecked = false;
            string? shortcut = null;
            if (line is SubLine sub)
            {
                label = sub.Entry.Title(msg);
            }
            else
            {
                var cl = (CmdLine)line;
                label = cl.Entry.Label?.Invoke(msg) ?? cl.Command.Title(msg);
                glyph = cl.Entry.Icon ?? cl.Command.Icon;
                disabled = (cl.Entry.DisabledReason ?? cl.Command.Enabled?.Invoke(cmdCtx))?.Invoke(msg);
                isChecked = cl.Entry.Checked?.Invoke() ?? cl.Command.Checked?.Invoke(cmdCtx) ?? false;
                var keys = cl.Entry.Keyless ? [] : _host.KeysOf(cl.Command);
                shortcut = keys.Length > 0 ? keys[0] : null;
            }

            var fg = disabled is null ? t.Color.Text.Primary : t.Color.Text.Disabled;
            var itemKids = new List<UiNode>(4);
            if (hasIconSlot)
            {
                IReadOnlyList<UiNode> slotKids = isChecked
                    ? [EditorControls.IconNode(null, IconName.Check, 14, new UiStyle { Color = fg })]
                    : glyph is { } g
                        ? [EditorControls.IconNode(null, g, t.Size.Icon)]
                        : [];
                itemKids.Add(new UiNode
                {
                    Key = "icon",
                    Style = new UiStyle
                    {
                        Width = 16,
                        Height = 16,
                        FlexShrink = 0,
                        AlignItems = AlignItems.Center,
                        JustifyContent = JustifyContent.Center,
                        Color = disabled is null ? t.Color.Text.Secondary : t.Color.Text.Disabled,
                    },
                    Children = slotKids,
                });
            }
            itemKids.Add(new UiNode
            {
                Key = "label",
                Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Body)),
                Style = new UiStyle { Color = fg, FlexGrow = 1, FlexShrink = 1, MinWidth = 0 },
            });
            if (shortcut is not null)
            {
                itemKids.Add(new UiNode
                {
                    Key = "keys",
                    Text = new UiText(shortcut, captionStyle, Verbatim: true),
                    Style = new UiStyle
                    {
                        Color = t.Color.Text.Tertiary,
                        FlexShrink = 0,
                        Padding = new Edges(0, 0, 0, 16),
                    },
                });
            }
            if (isSub)
            {
                itemKids.Add(new UiNode
                {
                    Key = "chevron",
                    Style = new UiStyle
                    {
                        Width = 16,
                        Height = 16,
                        FlexShrink = 0,
                        AlignItems = AlignItems.Center,
                        JustifyContent = JustifyContent.Center,
                        Color = t.Color.Text.Tertiary,
                    },
                    Children = [EditorControls.IconNode(null, IconName.ChevronRight, 14)],
                });
                itemKids.Add(new UiNode
                {
                    Key = "anchor",
                    PointerEvents = UiPointerEvents.None,
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = -t.Space[1],
                        Right = -t.Space[1],
                        Top = -t.Space[1],
                        Bottom = 0,
                    },
                });
            }

            UiHoverIntent? intent = line is SubLine sl
                ? new UiHoverIntent(
                    t.Motion.Delay.Submenu,
                    () =>
                    {
                        _host.Focus(id);
                        OpenSubmenu(n, sl, keyboard: false);
                    },
                    SafeTriangle: subOpened ? MenuId(n + 1) : null)
                : hasSubOpen
                    ? new UiHoverIntent(0.0, () =>
                    {
                        CloseFrom(n + 1);
                        _host.Focus(id);
                    })
                    : null;

            var capturedLine = line;
            children[i] = new UiNode
            {
                Key = line.Key,
                Role = UiRole.MenuItem,
                Name = label,
                Focusable = true,
                AutoFocus = string.Equals(level.Focus, line.Key, StringComparison.Ordinal),
                States = new UiStates
                {
                    Selected = isHighlighted,
                    Checked = isChecked ? UiCheckedState.Checked : null,
                    Disabled = disabled is not null ? true : null,
                    Expanded = isSub ? subOpened : null,
                },
                Tooltip = disabled is not null ? new UiTooltip(label, Reason: disabled) : null,
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    FlexShrink = 0,
                    Gap = t.Space[2],
                    Height = t.Size.Row,
                    Margin = Edges.Symmetric(0, t.Space[1]),
                    Padding = Edges.Symmetric(0, t.Space[2]),
                    Radius = t.Radius.Sm,
                    Cursor = "default",
                    Background = isHighlighted ? t.Color.State.Press : null,
                },
                OnFocus = () =>
                {
                    if (_chain is not { } c || n >= c.Levels.Count || !ReferenceEquals(c.Levels[n], level)) return;
                    if (string.Equals(level.Highlight, capturedLine.Key, StringComparison.Ordinal)) return;
                    level.Highlight = capturedLine.Key;
                    if (c.Levels.Count > n + 1) CloseFrom(n + 1);
                    _host.Rebuild();
                },
                OnPointerMove = _ =>
                {
                    if (!hasSubOpen && !isHighlighted) _host.Focus(id);
                },
                HoverIntent = intent,
                OnClick = _ => Activate(n, capturedLine, keyboard: false),
                Children = itemKids,
            };
        }

        var anchor = n == 0
            ? new UiPortalAnchor(spec.Anchor, UiPlacement.BottomStart, Offset: spec.Anchor.IsNode ? t.Space[1] : 2.0)
            : new UiPortalAnchor(
                $"{MenuId(n - 1)}/{_chain!.Value.Levels[n - 1].Highlight}/anchor",
                UiPlacement.RightStart,
                Offset: t.Space[1]);

        return new UiNode
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"menu-{n}"),
            Role = UiRole.Menu,
            Focusable = true,
            AutoFocus = n == 0 && !spec.Keyboard,
            Presence = n == 0 ? UiPresenceMode.FadeSlide : UiPresenceMode.Fade,
            Portal = new UiPortal(
                UiLayer.Overlay,
                Anchor: anchor,
                OnDismiss: reason => CloseFrom(reason == UiDismissReason.Escape ? n : 0)),
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                MinWidth = 200,
                MaxWidth = 360,
                Overflow = OverflowMode.Scroll,
                ScrollAxis = ScrollAxis.Y,
                Padding = Edges.Symmetric(t.Space[1], 0),
                Background = t.Color.Surface.Overlay,
                Radius = t.Radius.Md,
                Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                Shadows = t.ElevationShadows(ElevationLevel.Mid),
            },
            OnKeyDown = e =>
            {
                var activeLine = level.Lines.FirstOrDefault(l => string.Equals(l.Key, level.Highlight, StringComparison.Ordinal));
                if (e.Chord is "Right" or "Enter" or "Space")
                {
                    if (activeLine is null) return;
                    e.Stop();
                    Activate(n, activeLine, keyboard: true);
                }
                else if (e.Chord == "Left" && n > 0)
                {
                    e.Stop();
                    CloseFrom(n);
                }
                else if (e.Chord is "Tab" or "Shift+Tab")
                {
                    e.Stop();
                    CloseFrom(0);
                }
            },
            Children = children,
        };
    }
}
