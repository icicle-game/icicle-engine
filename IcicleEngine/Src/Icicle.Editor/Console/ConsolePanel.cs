using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Console;

/// <summary>Whose log the Console shows: the edited App's, the Play App's, or the Editor App's own.</summary>
public enum LogSource
{
    Game,
    Play,
    Editor,
}

public static class LogSourceExtensions
{
    public static readonly ImmutableArray<LogSource> All = [LogSource.Game, LogSource.Play, LogSource.Editor];

    public static string ToProtocolName(this LogSource source) => source switch
    {
        LogSource.Game => "game",
        LogSource.Play => "play",
        LogSource.Editor => "editor",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null),
    };

    public static bool TryParse(string value, out LogSource source)
    {
        switch (value)
        {
            case "game":
                source = LogSource.Game;
                return true;
            case "play":
                source = LogSource.Play;
                return true;
            case "editor":
                source = LogSource.Editor;
                return true;
            default:
                source = LogSource.Game;
                return false;
        }
    }

    public static string DisplayName(this LogSource source, MessageCatalog messages) => source switch
    {
        LogSource.Game => messages.Get(I18nKeys.ConsoleSourceGame),
        LogSource.Play => messages.Get(I18nKeys.ConsoleSourcePlay),
        LogSource.Editor => messages.Get(I18nKeys.ConsoleSourceEditor),
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null),
    };
}

public sealed record ConsoleOptions(
    Func<LogSource, WorldCache> Cache,
    Func<bool> Playing,
    Func<UiSurface?> Surface,
    IMenuController Menus,
    Action Rebuild,
    Action RequestFrame);

/// <summary>
/// The Console Panel: the active App's log as virtualized rows, consecutive duplicate records
/// collapsed with repeat count, level and keyword filters, source switching (Game/Play/Editor),
/// tail-follow auto-scroll, per-instance clear watermark, selection, and clipboard copy.
/// </summary>
public sealed class ConsolePanel : IEditorPanel
{
    private const string ListKey = "console-list";
    private const string FilterKey = "console-filter";
    // shortcut: keeps the newest 10k to 20k rows, matching WorldCache retention.
    private const int MaxGroups = 20_000;
    private const int TrimGroups = 10_000;

    private readonly record struct LevelSpec(LogLevel Level, string WireName, IconName Icon, IconTone Tone, string MessageKey);

    private static readonly ImmutableArray<LevelSpec> Levels =
    [
        new(LogLevel.Error, "error", IconName.Error, IconTone.Danger, "errors"),
        new(LogLevel.Warn, "warn", IconName.Warning, IconTone.Warning, "warnings"),
        new(LogLevel.Info, "info", IconName.Info, IconTone.Info, "info"),
        new(LogLevel.Debug, "debug", IconName.Debug, IconTone.Muted, "debug"),
    ];

    private sealed class LogGroup(long seq, LogRecord record)
    {
        public long Seq { get; } = seq;
        public LogRecord Record { get; } = record;
        public int Count { get; set; } = 1;
    }

    private sealed record ViewSnapshot(
        string Key,
        IReadOnlyList<LogGroup> Rows,
        IReadOnlyList<long> Ids,
        int ErrorCount,
        int WarnCount,
        int InfoCount,
        int DebugCount)
    {
        public int CountOf(LogLevel level) => level switch
        {
            LogLevel.Error => ErrorCount,
            LogLevel.Warn => WarnCount,
            LogLevel.Info => InfoCount,
            _ => DebugCount,
        };
    }

    private static readonly JsonObject FilterArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["levels"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.EnumSchema("debug", "info", "warn", "error")),
            ["text"] = JsonSchemaValidator.StringSchema(),
        });

    private static readonly JsonObject SourceArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["source"] = JsonSchemaValidator.EnumSchema("game", "play", "editor"),
        },
        required: ["source"]);

    private readonly ConsoleOptions _options;
    private readonly EditorList<long> _list;
    private readonly PanelFilter _filter;
    private readonly Dictionary<string, long> _clearedAt = new(StringComparer.Ordinal);
    private readonly HashSet<LogLevel> _shown = [LogLevel.Error, LogLevel.Warn, LogLevel.Info, LogLevel.Debug];
    private readonly List<LogGroup> _groups = [];

    private LogSource _chosen = LogSource.Game;
    private bool _played;
    private string? _instance;
    private long _seen;
    private long _nullClearedAt;
    private int _groupVersion;
    private int _panelVersion;
    private bool _lastFocused;
    private Selection<long> _selection = Selection<long>.Empty;
    private bool _follow = true;
    private double? _lastHeight;
    private EditorCommandRegistry? _registry;
    private ViewSnapshot? _view;

    public ConsolePanel(ConsoleOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _list = new EditorList<long>(new EditorListOptions<long>(
            Panel: PanelIds.Console,
            Key: ListKey,
            Rows: () => Current().Ids,
            Get: () => _selection,
            Set: next =>
            {
                _selection = next;
                Bump();
            },
            Surface: options.Surface,
            Rebuild: Bump,
            RequestFrame: options.RequestFrame,
            Menus: options.Menus,
            Menu: row => row == 0
                ? []
                : [new MenuCommand("console.copy"), new MenuCommand("console.copy-all"), new MenuCommand("console.clear")]));

        _filter = new PanelFilter(new PanelFilterOptions(
            Panel: PanelIds.Console,
            Key: FilterKey,
            Name: static m => m.Get(I18nKeys.ConsoleFilter),
            Surface: options.Surface,
            Rebuild: Bump,
            FocusList: () => _list.FocusList()));
    }

    /// <summary>Whose log the Console currently shows (auto-switches Game ↔ Play across Play Mode).</summary>
    public LogSource Source => ShownSource();

    /// <inheritdoc />
    public int Version => _panelVersion;

    /// <summary>Every App's World change may carry new log records, which Build reads as it draws.</summary>
    public void WorldChanged(AppSession app, IReadOnlySet<string>? components) => Bump();

    private void Bump()
    {
        _panelVersion++;
        _options.Rebuild();
    }

    private void SyncExternalChanges()
    {
        var prevSource = _chosen;
        var prevPlayed = _played;
        var src = ShownSource();
        var cache = _options.Cache(src);
        var end = cache.LogStart + cache.Log.Count;
        var focused = string.Equals(_options.Surface()?.FocusedPanel(), PanelIds.Console, StringComparison.Ordinal);
        if (src != prevSource ||
            _played != prevPlayed ||
            !string.Equals(cache.Instance, _instance, StringComparison.Ordinal) ||
            end > _seen ||
            focused != _lastFocused)
        {
            _lastFocused = focused;
            Sync();
            Bump();
        }
    }

    private LogSource ShownSource()
    {
        var now = _options.Playing();
        if (now != _played)
        {
            _played = now;
            if (now && _chosen == LogSource.Game) _chosen = LogSource.Play;
            if (!now && _chosen == LogSource.Play) _chosen = LogSource.Game;
        }
        return _chosen;
    }

    private WorldCache ActiveCache() => _options.Cache(ShownSource());

    private void Sync()
    {
        var cache = ActiveCache();
        if (!string.Equals(cache.Instance, _instance, StringComparison.Ordinal))
        {
            _instance = cache.Instance;
            _groups.Clear();
            _seen = _instance is null
                ? _nullClearedAt
                : _clearedAt.GetValueOrDefault(_instance);
            _selection = Selection<long>.Empty;
            _groupVersion++;
        }
        var end = cache.LogStart + cache.Log.Count;
        var start = Math.Max(_seen, cache.LogStart);
        for (var at = start; at < end; at++)
        {
            var r = cache.Log[(int)(at - cache.LogStart)];
            var last = _groups.Count > 0 ? _groups[^1] : null;
            if (last is not null &&
                last.Record.Level == r.Level &&
                string.Equals(last.Record.Source, r.Source, StringComparison.Ordinal) &&
                string.Equals(last.Record.Message, r.Message, StringComparison.Ordinal))
            {
                last.Count++;
            }
            else
            {
                _groups.Add(new LogGroup(at, r));
            }
            _groupVersion++;
        }
        if (end > _seen) _seen = end;
        if (_groups.Count >= MaxGroups)
            _groups.RemoveRange(0, TrimGroups);
    }

    private ViewSnapshot Current()
    {
        Sync();
        var mask =
            (_shown.Contains(LogLevel.Error) ? 1 : 0) |
            (_shown.Contains(LogLevel.Warn) ? 2 : 0) |
            (_shown.Contains(LogLevel.Info) ? 4 : 0) |
            (_shown.Contains(LogLevel.Debug) ? 8 : 0);
        var key = string.Create(CultureInfo.InvariantCulture, $"{_groupVersion}|{mask}|{_filter.Text}");
        if (_view is not null && string.Equals(_view.Key, key, StringComparison.Ordinal))
            return _view;

        var needle = _filter.Text;
        int err = 0, warn = 0, info = 0, dbg = 0;
        var rows = new List<LogGroup>();
        var ids = new List<long>();
        foreach (var g in _groups)
        {
            var r = g.Record;
            switch (r.Level)
            {
                case LogLevel.Error: err += g.Count; break;
                case LogLevel.Warn: warn += g.Count; break;
                case LogLevel.Info: info += g.Count; break;
                default: dbg += g.Count; break;
            }
            if (!_shown.Contains(r.Level)) continue;
            if (needle.Length > 0 &&
                !r.Message.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                !r.Source.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            rows.Add(g);
            ids.Add(g.Seq + 1);
        }
        _view = new ViewSnapshot(key, rows, ids, err, warn, info, dbg);
        return _view;
    }

    private static LevelSpec SpecOf(LogLevel level) => level switch
    {
        LogLevel.Error => Levels[0],
        LogLevel.Warn => Levels[1],
        LogLevel.Info => Levels[2],
        _ => Levels[3],
    };

    private static string FormatLines(IReadOnlyList<LogGroup> rows)
    {
        if (rows.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            var g = rows[i];
            var r = g.Record;
            var lvl = SpecOf(r.Level).WireName;
            sb.Append('[').Append(lvl).Append("] ").Append(r.Source).Append(": ").Append(r.Message);
            if (g.Count > 1)
                sb.Append(string.Create(CultureInfo.InvariantCulture, $" (×{g.Count})"));
        }
        return sb.ToString();
    }

    private JsonObject CopyRows(CommandContext ctx, IReadOnlyList<LogGroup> rows)
    {
        var copied = FormatLines(rows);
        _options.Surface()?.Copy(copied);
        var count = rows.Count;
        ctx.Status(m => m.Format(I18nKeys.ConsoleCopied, ("count", count)));
        return new JsonObject
        {
            ["text"] = copied,
            ["count"] = count,
        };
    }

    private static string FirstLineOf(LogRecord record)
    {
        var end = record.Message.IndexOf('\n', StringComparison.Ordinal);
        return end < 0 ? record.Message : record.Message[..end];
    }

    private UiNode BuildRow(BuildContext ctx, LogGroup g)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var r = g.Record;
        var spec = SpecOf(r.Level);
        var first = FirstLineOf(r);
        UiColor? tint = r.Level switch
        {
            LogLevel.Error => t.Color.Status.DangerMuted,
            LogLevel.Warn => t.Color.Status.WarningMuted,
            _ => null,
        };
        var rowId = g.Seq + 1;
        var background = _list.Background(t, rowId);
        var bodyChildren = new List<UiNode>(4)
        {
            EditorControls.IconNode("level", spec.Icon, t.Size.Icon, new UiStyle
            {
                FlexShrink = 0.0,
                Color = UiIcons.IconToneColor(t, spec.Tone),
            }),
            new UiNode
            {
                Key = "msg",
                Style = new UiStyle
                {
                    FlexGrow = 1.0,
                    FlexShrink = 1.0,
                    MinWidth = 0.0,
                    Color = r.Level == LogLevel.Debug ? t.Color.Text.Secondary : t.Color.Text.Primary,
                },
                Text = new UiText(first, EditorControls.TextStyleOf(t.Type.Mono), Verbatim: true),
            },
        };
        if (g.Count > 1)
        {
            var captionMono = EditorControls.TextStyleOf(t.Type.Caption) with { Family = "mono" };
            bodyChildren.Add(new UiNode
            {
                Key = "count",
                Style = new UiStyle
                {
                    FlexShrink = 0.0,
                    Padding = Edges.Symmetric(0.0, 6.0),
                    Radius = t.Radius.Sm,
                    Background = tint ?? t.Color.Surface.Raised,
                    Color = t.Color.Text.Secondary,
                },
                Text = new UiText(msg.Format(I18nKeys.ConsoleRepeated, ("count", g.Count)), captionMono),
            });
        }
        bodyChildren.Add(new UiNode
        {
            Key = "source",
            Style = new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Tertiary },
            Text = new UiText(r.Source, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: true),
        });

        return _list.Row(rowId, new UiNode
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"row-{g.Seq}"),
            Role = UiRole.ListItem,
            Name = first,
            Style = new UiStyle
            {
                Padding = Edges.Symmetric(0.0, 4.0),
                Background = tint,
            },
            Children =
            [
                new UiNode
                {
                    Key = "body",
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        MinWidth = 0.0,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Gap = 8.0,
                        Padding = Edges.Symmetric(0.0, 4.0),
                        Radius = t.Radius.Sm,
                        Background = background,
                    },
                    Variants = EditorControls.RowHover(t, background),
                    Children = bodyChildren,
                },
            ],
        });
    }

    private UiNode BuildToolbar(BuildContext ctx, ViewSnapshot snap)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var fmt = ctx.Formatters;
        var captionMono = EditorControls.TextStyleOf(t.Type.Caption) with { Family = "mono" };

        var levelButtons = new UiNode[Levels.Length];
        for (var i = 0; i < Levels.Length; i++)
        {
            var spec = Levels[i];
            var on = _shown.Contains(spec.Level);
            var title = msg.Get("console", spec.MessageKey);
            levelButtons[i] = new UiNode
            {
                Key = $"level-{spec.WireName}",
                Role = UiRole.Button,
                Name = title,
                States = new UiStates { Checked = on ? UiCheckedState.Checked : UiCheckedState.Unchecked },
                Tooltip = new UiTooltip(title),
                Style = new UiStyle
                {
                    Height = t.Size.Control,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 4.0,
                    Padding = Edges.Symmetric(0.0, 6.0),
                    Radius = t.Radius.Sm,
                    Background = on ? t.Color.State.Press : null,
                    Color = on ? t.Color.Text.Secondary : t.Color.Text.Disabled,
                },
                Variants = new UiVariants
                {
                    Hover = new UiPaintStyle
                    {
                        Background = on
                            ? ColorMath.Composite(t.Color.State.Hover, t.Color.State.Press)
                            : t.Color.State.Hover,
                    },
                },
                Children =
                [
                    EditorControls.IconNode("icon", spec.Icon, t.Size.Icon, new UiStyle
                    {
                        Color = on ? UiIcons.IconToneColor(t, spec.Tone) : t.Color.Text.Disabled,
                    }),
                    new UiNode
                    {
                        Key = "count",
                        Text = new UiText(fmt.Integer(snap.CountOf(spec.Level)), captionMono, Verbatim: true),
                    },
                ],
                OnClick = _ =>
                {
                    if (!_shown.Remove(spec.Level)) _shown.Add(spec.Level);
                    Bump();
                },
            };
        }

        return new UiNode
        {
            Key = "console-toolbar",
            Role = UiRole.Toolbar,
            Style = new UiStyle
            {
                Height = t.Size.Toolbar,
                FlexShrink = 0.0,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 8.0,
                Padding = Edges.Symmetric(0.0, 8.0),
            },
            Children =
            [
                _filter.Node(ctx, new UiStyle { MaxWidth = 320.0 }),
                new UiNode
                {
                    Key = "levels",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Gap = 2.0,
                    },
                    Children = levelButtons,
                },
            ],
        };
    }

    /// <inheritdoc />
    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        _lastFocused = string.Equals(_options.Surface()?.FocusedPanel(), PanelIds.Console, StringComparison.Ordinal);
        var snap = Current();
        var inner = snap.Rows.Count == 0
            ? EditorControls.EmptyState(ctx, ListKey, msg.Get(_groups.Count == 0 ? I18nKeys.ConsoleEmpty : I18nKeys.ConsoleNoMatches))
            : UiTree.VirtualList(
                key: ListKey,
                count: snap.Rows.Count,
                rowHeight: t.Size.Row,
                row: i => BuildRow(ctx, snap.Rows[i]),
                style: new UiStyle { FlexGrow = 1.0, FlexBasis = 0.0, MinHeight = 0.0 },
                label: i => FirstLineOf(snap.Rows[i].Record));

        var body = _list.Node(inner with { Name = msg.Get(I18nKeys.PanelsConsole) });
        return new UiNode
        {
            Key = "console",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexDirection = FlexDirection.Column,
                MinHeight = 0.0,
            },
            Children = [BuildToolbar(ctx, snap), body],
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<UiNode> Actions(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var shown = ShownSource();
        var isPlaying = _options.Playing();
        var sourceButtons = new UiNode[LogSourceExtensions.All.Length];
        for (var i = 0; i < LogSourceExtensions.All.Length; i++)
        {
            var id = LogSourceExtensions.All[i];
            var wire = id.ToProtocolName();
            var on = shown == id;
            var off = id == LogSource.Play && !isPlaying;
            var name = id.DisplayName(msg);
            sourceButtons[i] = new UiNode
            {
                Key = $"console-source-{wire}",
                Role = UiRole.Button,
                Name = name,
                States = new UiStates
                {
                    Checked = on ? UiCheckedState.Checked : UiCheckedState.Unchecked,
                    Disabled = off ? true : null,
                },
                Tooltip = new UiTooltip(name, Reason: off ? msg.Get(I18nKeys.CommandsAvailableWhilePlaying) : null),
                Style = new UiStyle
                {
                    Height = t.Size.Control,
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Padding = Edges.Symmetric(0.0, 6.0),
                    Radius = t.Radius.Sm,
                    Background = on ? t.Color.State.Press : null,
                    Color = off
                        ? t.Color.Text.Disabled
                        : on ? t.Color.Text.Primary : t.Color.Text.Secondary,
                },
                Variants = off
                    ? new UiVariants()
                    : new UiVariants { Hover = new UiPaintStyle { Background = t.Color.State.Hover } },
                Children =
                [
                    new UiNode
                    {
                        Key = "label",
                        Text = new UiText(name, EditorControls.TextStyleOf(t.Type.Caption)),
                    },
                ],
                OnClick = off
                    ? null
                    : e => EditorAsync.Track(_registry?.RunAsync("console.source", new JsonObject { ["source"] = wire }, CommandSource.Button, interactive: false), "cmd:console.source"),
            };
        }

        var sources = new UiNode
        {
            Key = "console-sources",
            Role = UiRole.Group,
            Name = msg.Get(I18nKeys.ConsoleSource),
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 2.0,
            },
            Children = sourceButtons,
        };

        return
        [
            sources,
            EditorControls.IconButton(t, new IconButtonSpec(
                Key: "console-clear",
                Icon: IconName.Delete,
                Tooltip: ctx.CommandTooltip("console.clear"),
                OnClick: e => EditorAsync.Track(_registry?.RunAsync("console.clear", null, CommandSource.Button, interactive: false), "cmd:console.clear"))),
        ];
    }

    /// <summary>Once a frame, before UI layout: settles list focus and keeps scrolled to the newest row while tail-following.</summary>
    public void Frame(PanelFrame frame)
    {
        SyncExternalChanges();
        _list.Frame();
        var s = _options.Surface();
        if (s is null) return;
        var box = s.Tree.FindKey(ListKey);
        if (box?.Node.Virtual is null)
        {
            _lastHeight = null;
            return;
        }
        var bottom = box.ScrollHeight - box.Height;
        var (_, y) = s.Tree.ScrollPosition(box.Id);
        // A list that grew keeps following; one that did not tells where the user left it.
        if (_lastHeight.HasValue && box.ScrollHeight == _lastHeight.Value)
        {
            _follow = y >= bottom - 1.0;
        }
        else if (_follow && y < bottom)
        {
            s.Tree.ScrollTo(box.Id, 0.0, bottom);
            _options.RequestFrame();
        }
        _lastHeight = box.ScrollHeight;
    }

    /// <summary>Registers all six <c>console.*</c> Editor commands.</summary>
    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;

        commands.Register(new EditorCommand(
            Id: "console.filter",
            Title: static m => m.Get(I18nKeys.CommandsConsoleFilter),
            Run: async (ctx, args) =>
            {
                if (args is JsonObject obj)
                {
                    if (obj["levels"] is JsonArray levelsArr)
                    {
                        _shown.Clear();
                        foreach (var item in levelsArr)
                        {
                            if (!JsonNodeHelpers.TryGetString(item, out var ls)) continue;
                            _shown.Add(ls switch
                            {
                                "error" => LogLevel.Error,
                                "warn" => LogLevel.Warn,
                                "info" => LogLevel.Info,
                                _ => LogLevel.Debug,
                            });
                        }
                    }
                    if (JsonNodeHelpers.TryGetString(obj["text"], out var text))
                        _filter.Text = text;
                }
                await _filter.FocusAsync(commands, ctx.Source);
                return null;
            })
        {
            ParamsSchema = FilterArgsSchema,
        });

        commands.Register(new EditorCommand(
            Id: "console.source",
            Title: static m => m.Get(I18nKeys.CommandsConsoleSource),
            Run: (_, args) =>
            {
                var raw = ((JsonObject)args!)["source"]!.GetValue<string>();
                if (!LogSourceExtensions.TryParse(raw, out var next))
                    throw new InvalidOperationException($"Unknown console source \"{raw}\".");
                if (next == LogSource.Play && !_options.Playing())
                    throw new InvalidOperationException(MessageCatalog.EnUs.Get(I18nKeys.CommandsAvailableWhilePlaying));
                ShownSource();
                _chosen = next;
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = SourceArgsSchema,
            Ask = async ctx =>
            {
                var items = LogSourceExtensions.All.Select(id =>
                {
                    var wire = id.ToProtocolName();
                    return new QuickPickItem<JsonObject>(
                        Id: wire,
                        Value: new JsonObject { ["source"] = wire },
                        Label: m => id.DisplayName(m));
                }).ToArray();
                var (picked, val) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.ConsoleSearchSources),
                    Items: items,
                    ActiveId: ShownSource().ToProtocolName()));
                return picked && val is not null ? (true, (JsonNode)val) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "console.clear",
            Title: static m => m.Get(I18nKeys.CommandsConsoleClear),
            Run: (_, _) =>
            {
                Sync();
                if (_instance is null) _nullClearedAt = _seen;
                else _clearedAt[_instance] = _seen;
                _groups.Clear();
                _selection = Selection<long>.Empty;
                _groupVersion++;
                Bump();
                return Task.FromResult<JsonNode?>(null);
            }));

        commands.Register(new EditorCommand(
            Id: "console.copy",
            Title: static m => m.Get(I18nKeys.CommandsConsoleCopy),
            Run: (ctx, _) =>
            {
                var chosen = new HashSet<long>(_selection.Ids);
                var matched = Current().Rows.Where(g => chosen.Contains(g.Seq + 1)).ToArray();
                return Task.FromResult<JsonNode?>(CopyRows(ctx, matched));
            }));

        commands.Register(new EditorCommand(
            Id: "console.copy-all",
            Title: static m => m.Get(I18nKeys.CommandsConsoleCopyAll),
            Run: (ctx, _) => Task.FromResult<JsonNode?>(CopyRows(ctx, Current().Rows))));

        commands.Register(new EditorCommand(
            Id: "console.select-all",
            Title: static m => m.Get(I18nKeys.CommandsConsoleSelectAll),
            Run: (_, _) =>
            {
                _selection = SelectionOps.Of(Current().Ids);
                Bump();
                return Task.FromResult<JsonNode?>(null);
            }));
    }
}
