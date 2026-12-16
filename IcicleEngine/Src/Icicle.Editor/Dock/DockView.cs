using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dnd;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Dock;

/// <summary>Persistence abstraction for a project's Editor TOML files such as <c>.icicle/editor/layout.toml</c>.</summary>
public interface ILayoutStore
{
    /// <summary>Reads the stored text, or <see langword="null"/> when the file does not exist.</summary>
    Task<string?> ReadAsync();

    /// <summary>Writes the serialized layout text.</summary>
    Task WriteAsync(string text);
}

/// <summary>What the shell tells every panel once a frame: the step's seconds, the Editor clock, whether its tab is shown, and the Play state.</summary>
public readonly record struct PanelFrame(double Dt, double Now, bool Visible, PlayState Play);

/// <summary>
/// One Editor panel: the content rendered inside its dock island, and the lifecycle the shell delivers to
/// every listed panel through <see cref="EditorPanels"/>. Every member but <see cref="Build"/> does nothing by default.
/// </summary>
public interface IEditorPanel
{
    /// <summary>The panel's one revision counter in its <c>BuildBoundary</c> memo dependencies; reading it changes nothing.</summary>
    int Version => 0;

    /// <summary>Builds the panel body node.</summary>
    UiNode Build(BuildContext ctx);

    /// <summary>Optional panel-specific header actions displayed before the tab-strip controls.</summary>
    IReadOnlyList<UiNode>? Actions(BuildContext ctx) => null;

    /// <summary>Registers the panel's Editor Commands.</summary>
    void Register(EditorCommandRegistry registry) { }

    /// <summary>Applies the user's <c>settings.toml</c>.</summary>
    void Configure(JsonObject settings) { }

    /// <summary>Resets per-Project state when a Project opens; its synchronous part runs before any panel's is awaited.</summary>
    Task OpenedAsync() => Task.CompletedTask;

    /// <summary>Once a frame, before the UI builds.</summary>
    void Frame(PanelFrame frame) { }

    /// <summary>The World of <paramref name="app"/> changed; <paramref name="components"/> is null when everything must be read again.</summary>
    void WorldChanged(AppSession app, IReadOnlySet<string>? components) { }

    /// <summary>Cancels a pointer or field gesture in progress, putting back what it changed.</summary>
    Task CancelGesturesAsync() => Task.CompletedTask;

    /// <summary>Adds the panel's part of the <c>editor.state</c> snapshot.</summary>
    void State(JsonObject state) { }
}

/// <summary>Pairs a static <see cref="PanelSpec"/> with its live <see cref="IEditorPanel"/> content.</summary>
public sealed record DockPanel(PanelSpec Spec, IEditorPanel Content);

/// <summary>What a <see cref="DockView"/> needs from the shell; <c>Shared</c> is the shell's revision of state every panel may read (selection, catalogue, appearance, Commands).</summary>
public sealed record DockOptions(
    IReadOnlyList<DockPanel> Panels,
    Func<PlayState> Play,
    Func<UiSurface?> Surface,
    Action Rebuild,
    Action<EditorToast> Toast,
    Action RequestFrame,
    IMenuController Menus,
    Func<ILayoutStore?>? Store = null,
    int SaveDelayMs = DockView.DefaultSaveDelayMs,
    Func<int>? Shared = null);

/// <summary>Built dock root node and drag-preview overlay nodes.</summary>
public sealed record DockBuildResult(UiNode Dock, IReadOnlyList<UiNode> Overlay);

/// <summary>
/// Renders dock panel groups as rounded islands with tab strips, hover-intent splitters,
/// 5-zone tab drag docking + outer edge splits, maximize/restore, debounced TOML v3 saving,
/// and per-panel <c>BuildBoundary</c> memoization (<c>panel:&lt;id&gt;</c>) on the panel's
/// <see cref="IEditorPanel.Version"/>, the shell's shared revision, the Play state, focus, the drag target and the panel's laid-out box.
/// </summary>
public sealed class DockView : IDisposable
{
    public const int DefaultSaveDelayMs = 500;
    public const double SplitterHoverMs = 150.0;

    private static readonly ImmutableArray<DockSide> Sides =
        [DockSide.Left, DockSide.Right, DockSide.Top, DockSide.Bottom];

    private sealed class TabFit(string tabs)
    {
        public int Tier { get; set; }
        public string Tabs { get; } = tabs;
        public double[] Need { get; } = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity];
    }

    private sealed class PendingFocus(string panel, UiInputModality modality, string? from, bool start)
    {
        public string? Tab { get; set; }
        public string Panel { get; } = panel;
        public UiInputModality Modality { get; } = modality;
        public string? From { get; } = from;
        public bool Start { get; } = start;
    }

    private sealed record ResizeDrag(DockLayout Layout, DockSplit Split, double Total);

    private readonly record struct DockPreview(bool IsLine, double X, double Y, double Width, double Height)
    {
        public JsonObject ToJson() => IsLine
            ? new JsonObject { ["kind"] = "line", ["x"] = X, ["y"] = Y, ["h"] = Height }
            : new JsonObject { ["kind"] = "rect", ["x"] = X, ["y"] = Y, ["w"] = Width, ["h"] = Height };

        public static DockPreview? FromJson(JsonNode? node)
        {
            if (node is not JsonObject obj || !JsonNodeHelpers.TryGetString(obj["kind"], out var kind))
                return null;
            if (kind == "line" &&
                JsonNodeHelpers.TryGetDouble(obj["x"], out var lx) &&
                JsonNodeHelpers.TryGetDouble(obj["y"], out var ly) &&
                JsonNodeHelpers.TryGetDouble(obj["h"], out var lh))
            {
                return new DockPreview(true, lx, ly, 0.0, lh);
            }
            if (kind == "rect" &&
                JsonNodeHelpers.TryGetDouble(obj["x"], out var rx) &&
                JsonNodeHelpers.TryGetDouble(obj["y"], out var ry) &&
                JsonNodeHelpers.TryGetDouble(obj["w"], out var rw) &&
                JsonNodeHelpers.TryGetDouble(obj["h"], out var rh))
            {
                return new DockPreview(false, rx, ry, rw, rh);
            }
            return null;
        }
    }

    private readonly record struct DockDrop(DockTarget Target, DockPreview Preview);

    // Everything a panel's Build reads beyond its own state: one field per dependency, read as the dock builds.
    private readonly record struct PanelMemoDeps(
        DesignTokens Tokens,
        MessageCatalog Messages,
        int Version,
        int Shared,
        PlayState Play,
        bool Focused,
        string? DragTarget,
        double? Width,
        double? Height) : IEquatable<PanelMemoDeps>
    {
        public bool Equals(PanelMemoDeps other) =>
            ReferenceEquals(Tokens, other.Tokens) &&
            ReferenceEquals(Messages, other.Messages) &&
            Version == other.Version &&
            Shared == other.Shared &&
            Play == other.Play &&
            Focused == other.Focused &&
            string.Equals(DragTarget, other.DragTarget, StringComparison.Ordinal) &&
            Width == other.Width &&
            Height == other.Height;

        public override int GetHashCode() =>
            HashCode.Combine(
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Tokens),
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Messages),
                Version,
                Shared,
                Play,
                Focused,
                DragTarget,
                HashCode.Combine(Width, Height));
    }

    private readonly DockOptions _options;
    private readonly Dictionary<string, DockPanel> _panelById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _panelBoundaryKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TabFit> _fits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (double X, double Width)> _marks = new(StringComparer.Ordinal);
    private readonly Lock _saveLock = new();

    private DockLayout? _layout;
    private bool _provisional;
    private bool _unreadable;
    private Timer? _saveTimer;
    private (ILayoutStore Store, string Text)? _pendingSave;
    private bool _disposed;
    private string _drawn = string.Empty;
    private PendingFocus? _pendingFocus;
    private bool _focusedOnce;
    private string? _hovered;
    private string? _restingOn;
    private string _builtLocale = string.Empty;
    private ResizeDrag? _resizing;
    private LayoutBase _base = new(LayoutBaseKind.Preset, "default");
    private DockNode? _applied;
    private Func<double, double> _heightOf = static h => h;

    public DockView(DockOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        foreach (var panel in options.Panels)
        {
            _panelById[panel.Spec.Id] = panel;
            _panelBoundaryKeys[panel.Spec.Id] = $"panel:{panel.Spec.Id}";
        }
    }

    public DockLayout? Layout => _layout;

    /// <summary>What the current layout was applied from, and whether its arrangement changed since (active tab alone excluded).</summary>
    public AppliedLayout Applied => new(
        _base,
        _layout is null || _applied is null ||
        !string.Equals(ArrangementOf(_layout.Root), ArrangementOf(_applied), StringComparison.Ordinal));

    /// <summary>Brings an open panel to the front of its group and moves focus into it without showing a ring.</summary>
    public void Show(string panel)
    {
        if (_layout is null || DockModel.GroupOf(_layout, panel) is null) return;
        Change(DockModel.Activate(_layout, panel));
        AskFocus(panel, UiInputModality.Pointer);
    }

    /// <summary>Whether <paramref name="panel"/> is the active tab of its group and no other group is maximized.</summary>
    public bool Shows(string panel)
    {
        var layout = _layout;
        if (layout is null) return false;
        var group = DockModel.GroupOf(layout, panel);
        return group is not null
            && group.Active == panel
            && (layout.Maximized is null || layout.Maximized == group.Id);
    }

    /// <summary>Applies <paramref name="next"/> (or builds preset <paramref name="to"/> for the current window size).</summary>
    public void Apply(LayoutBase to, DockLayout? next = null)
    {
        ArgumentNullException.ThrowIfNull(to);
        _base = to;
        var s = _options.Surface();
        var known = s is not null && s.Tree.Width > 0.0;
        var preset = LayoutPresetExtensions.TryParseId(to.Id, out var parsed) ? parsed : LayoutPreset.Default;
        var shown = next ?? DockModel.PresetLayout(
            preset,
            known ? s!.Tree.Width : 1600.0,
            _heightOf(known ? s!.Tree.Height : 900.0));
        _applied = shown.Root;
        Change(shown, same: true);
        _provisional = next is null && !known;
    }

    /// <summary>Keeps the displayed layout while recording it as modified relative to <paramref name="to"/>.</summary>
    public void Rebase(LayoutBase to)
    {
        ArgumentNullException.ThrowIfNull(to);
        _base = to;
        _applied = null;
        if (_layout is not null) Change(_layout, same: true);
    }

    /// <summary>
    /// Loads the project's persisted <c>layout.toml</c>; an empty file is no saved layout. A file that fails to read or
    /// parse shows Default, is toasted once with the reason, and is never written until a later load reads it.
    /// </summary>
    public async Task LoadAsync()
    {
        CancelSave();
        _unreadable = false;
        _layout = null;
        _focusedOnce = false;
        _provisional = false;
        _base = new LayoutBase(LayoutBaseKind.Preset, "default");
        _applied = null;
        var store = _options.Store?.Invoke();
        if (store is null) return;

        DockLayout layout;
        AppliedLayout stored;
        try
        {
            var text = await store.ReadAsync();
            if (string.IsNullOrWhiteSpace(text)) return;
            layout = DockModel.ParseLayout(text, _panelById.ContainsKey);
            stored = DockModel.ParseApplied(text);
        }
        catch (Exception ex)
        {
            Unreadable(ex.Message);
            return;
        }
        _layout = layout;
        _base = stored.Base;
        _applied = stored.Modified ? null : layout.Root;
    }

    /// <summary>Per-frame maintenance: ensures default layout, delivers pending focus, adapts tab tiers, and tracks indicator marks.</summary>
    public void Frame(Func<double, double> dockHeight)
    {
        ArgumentNullException.ThrowIfNull(dockHeight);
        _heightOf = dockHeight;
        var s = _options.Surface();
        if (s is null) return;

        if (_layout is null || (_provisional && s.Tree.Width > 0.0))
        {
            Ensure(s.Tree, dockHeight);
            _options.Rebuild();
        }
        if (!_focusedOnce && _layout is not null)
        {
            _focusedOnce = true;
            var groups0 = DockModel.GroupsOf(_layout.Root);
            if (!groups0.IsEmpty && _pendingFocus is null)
                AskFocus(groups0[0].Active, UiInputModality.Pointer, start: true);
        }
        var focusedId = s.State.FocusedId;
        if (_pendingFocus?.Start == true && focusedId is not null && !string.Equals(focusedId, _pendingFocus.Tab, StringComparison.Ordinal))
            _pendingFocus = null;
        if (_pendingFocus is not null && !FocusIn(s, _pendingFocus.Panel, _pendingFocus.Modality))
            _options.RequestFrame();

        var groups = _layout is not null ? DockModel.GroupsOf(_layout.Root) : ImmutableArray<DockGroup>.Empty;
        foreach (var g in groups)
        {
            var tabs = s.Tree.FindKey($"tabs-{g.Id}");
            var strip = tabs is null ? null : s.Tree.FindLayout($"{tabs.Id}/strip");
            var first = Find($"tab-{g.Panels[0]}");
            var last = Find($"tab-{g.Panels[^1]}");
            if (strip is null || first is null || last is null) continue;

            var key = $"{string.Join(',', g.Panels)}|{g.Active}|{_builtLocale}";
            if (!_fits.TryGetValue(g.Id, out var fit) || !string.Equals(fit.Tabs, key, StringComparison.Ordinal))
            {
                _fits[g.Id] = new TabFit(key);
                continue;
            }
            var used = last.X + last.Width - first.X;
            fit.Need[fit.Tier] = used;
            double Room(int tier) => strip.Width + 0.5 + (fit.Tier == 2 && tier < 2 ? last.Height + 4.0 : 0.0);
            if (used > Room(fit.Tier) && fit.Tier < 2) fit.Tier++;
            else if (fit.Tier > 0 && fit.Need[fit.Tier - 1] <= Room(fit.Tier - 1)) fit.Tier--;
        }

        _marks.Clear();
        foreach (var g in groups)
        {
            var tabs = s.Tree.FindKey($"tabs-{g.Id}");
            var strip = tabs is null ? null : s.Tree.FindLayout($"{tabs.Id}/strip");
            var active = strip is null ? null : s.Tree.FindLayout($"{strip.Id}/tab-{g.Active}");
            if (active is not null && strip is not null)
                _marks[g.Id] = (active.X - strip.X, active.Width);
        }

        var state = BuildDrawnSignature(FocusedPanel(), DragOver(), groups);
        if (!string.Equals(state, _drawn, StringComparison.Ordinal))
        {
            _drawn = state;
            _options.Rebuild();
        }
    }

    /// <summary>Builds the dock tree and any active tab-drag drop preview overlay.</summary>
    public DockBuildResult Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        _builtLocale = ctx.Locale;
        var s = _options.Surface();
        if (_layout is null && s is not null)
            Ensure(s.Tree, h => h - t.Size.Header - t.Size.StatusBar - t.Size.Island.Gap);

        var focus = FocusedPanel();
        var preview = DragOver();
        var dock = new UiNode
        {
            Key = "dock",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinHeight = 0.0,
                FlexDirection = FlexDirection.Row,
                Margin = Edges.Symmetric(0.0, t.Size.Island.Gap),
            },
            Drop = new UiDrop(
                Accept: (payload, at) =>
                {
                    var tab = DragPayloads.TabOf(payload);
                    var drop = tab is null ? null : DropAt(tab.Panel, at);
                    return drop is { } d ? new UiDropAcceptance(UiDropEffect.Move, d.Preview.ToJson()) : null;
                },
                OnDrop: (payload, at, _) =>
                {
                    var tab = DragPayloads.TabOf(payload);
                    var drop = tab is null ? null : DropAt(tab.Panel, at);
                    if (tab is not null && drop is { } d && _layout is not null)
                        Change(DockModel.MovePanel(_layout, tab.Panel, d.Target));
                }),
            Children = _layout is not null ? [Fill(BuildNode(ctx, _layout.Root, [], focus))] : [],
        };

        var overlay = new List<UiNode>(1);
        if (preview is { IsLine: false } rect)
        {
            overlay.Add(new UiNode
            {
                Key = "drop-preview",
                PointerEvents = UiPointerEvents.None,
                LayoutTransition = true,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = rect.X,
                    Top = rect.Y,
                    Width = rect.Width,
                    Height = rect.Height,
                    Radius = t.Size.Island.Radius,
                    Background = t.Color.Accent.Muted,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Accent.Base),
                },
            });
        }
        else if (preview is { IsLine: true } line)
        {
            overlay.Add(new UiNode
            {
                Key = "drop-line",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = line.X,
                    Top = line.Y,
                    Width = t.Stroke.Indicator,
                    Height = line.Height,
                    Background = t.Color.Accent.Base,
                },
            });
        }

        return new DockBuildResult(dock, overlay);
    }

    /// <summary>Registers all dock and panel focus/move commands into <paramref name="registry"/>.</summary>
    public void Register(EditorCommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var panelArg = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["panel"] = new JsonObject { ["type"] = "string" } },
            ["additionalProperties"] = false,
        };

        string? KnownPanel(JsonNode? args)
        {
            if (args is not JsonObject obj || obj["panel"] is null) return null;
            if (!JsonNodeHelpers.TryGetString(obj["panel"], out var panel)) return null;
            if (!_panelById.ContainsKey(panel))
                throw new InvalidOperationException($"No Panel \"{panel}\".");
            return panel;
        }

        registry.Register(new EditorCommand(
            Id: "dock.toggle-maximize",
            Title: static m => m.Get(I18nKeys.DockToggleMaximize),
            Run: (_, args) =>
            {
                var panel = KnownPanel(args);
                var g = panel is null ? FocusedGroup() : (_layout is null ? null : DockModel.GroupOf(_layout, panel));
                if (g is null) throw new InvalidOperationException($"The Panel \"{panel}\" is not open.");
                Maximize(g.Id);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = (JsonObject)panelArg.DeepClone(),
        });

        registry.Register(new EditorCommand(
            Id: "dock.close-tab",
            Title: static m => m.Get(I18nKeys.DockCloseTab),
            Run: (_, args) =>
            {
                var id = KnownPanel(args) ?? FocusedGroup()?.Active;
                if (id is null || _layout is null || DockModel.GroupOf(_layout, id) is null)
                    throw new InvalidOperationException($"The Panel \"{id}\" is not open.");
                if (!_panelById[id].Spec.Closable)
                    throw new InvalidOperationException($"The Panel \"{id}\" cannot be closed.");
                Close(id);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = (JsonObject)panelArg.DeepClone(),
        });

        registry.Register(new EditorCommand(
            Id: "dock.close-other-tabs",
            Title: static m => m.Get(I18nKeys.DockCloseOtherTabs),
            Run: (_, args) =>
            {
                var id = KnownPanel(args) ?? FocusedGroup()?.Active;
                var g = id is null || _layout is null ? null : DockModel.GroupOf(_layout, id);
                if (g is null || _layout is null || id is null)
                    throw new InvalidOperationException($"The Panel \"{id}\" is not open.");
                var next = DockModel.Activate(_layout, id);
                foreach (var p in g.Panels)
                {
                    if (!string.Equals(p, id, StringComparison.Ordinal) &&
                        _panelById.TryGetValue(p, out var dp) &&
                        dp.Spec.Closable)
                    {
                        next = DockModel.ClosePanel(next, p);
                    }
                }
                Change(next);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = (JsonObject)panelArg.DeepClone(),
        });

        registry.Register(new EditorCommand(
            Id: "panel.move-to",
            Title: static m => m.Get(I18nKeys.DockMovePanelTo),
            Run: (_, args) =>
            {
                var obj = (JsonObject)args!;
                var panel = obj["panel"]!.GetValue<string>();
                if (!_panelById.ContainsKey(panel))
                    throw new InvalidOperationException($"No Panel \"{panel}\".");
                var target = (JsonObject)obj["target"]!;
                var targetGroup = target["group"]!.GetValue<string>();
                var edgeStr = JsonNodeHelpers.TryGetString(target["edge"], out var es) ? es : null;

                var from = _layout is null ? null : DockModel.GroupOf(_layout, panel);
                var to = _layout is null ? null : DockModel.GroupsOf(_layout.Root).FirstOrDefault(g => string.Equals(g.Id, targetGroup, StringComparison.Ordinal));
                if (_layout is null || from is null)
                    throw new InvalidOperationException($"The Panel \"{panel}\" is not open.");
                if (to is null)
                    throw new InvalidOperationException($"No group \"{targetGroup}\" in the Layout.");

                if (edgeStr is null)
                {
                    if (ReferenceEquals(to, from) || string.Equals(to.Id, from.Id, StringComparison.Ordinal))
                        throw new InvalidOperationException($"The Panel \"{panel}\" is in the group \"{to.Id}\" already.");
                    Change(DockModel.MovePanel(_layout, panel, new DockTabsTarget(to.Id, to.Panels.Length)));
                    return Task.FromResult<JsonNode?>(null);
                }

                if (string.Equals(to.Id, from.Id, StringComparison.Ordinal) && from.Panels.Length == 1)
                    throw new InvalidOperationException($"The Panel \"{panel}\" is alone in its group, so it cannot split it.");

                var island = Find($"island-{to.Id}")
                    ?? throw new InvalidOperationException($"The group \"{to.Id}\" is not laid out yet.");
                var side = ParseSide(edgeStr);
                var span = side is DockSide.Left or DockSide.Right ? island.Width : island.Height;
                var size = DockModel.HalfOf(span, DockModel.Gap);
                Change(DockModel.MovePanel(_layout, panel, new DockSplitTarget(to.Id, side, size, span)));
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = new JsonObject
            {
                ["type"] = "object",
                ["required"] = JsonUtil.StringArray(["panel", "target"]),
                ["properties"] = new JsonObject
                {
                    ["panel"] = new JsonObject { ["type"] = "string" },
                    ["target"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = JsonUtil.StringArray(["group"]),
                        ["properties"] = new JsonObject
                        {
                            ["group"] = new JsonObject { ["type"] = "string" },
                            ["edge"] = new JsonObject { ["enum"] = JsonUtil.StringArray(["left", "right", "top", "bottom"]) },
                        },
                        ["additionalProperties"] = false,
                    },
                },
                ["additionalProperties"] = false,
            },
            Enabled = _ => FocusedGroup() is not null ? null : static m => m.Get(I18nKeys.DockRequiresPanel),
            Ask = async ctx =>
            {
                var from = FocusedGroup();
                if (from is null || _layout is null) return (false, null);
                var panel = from.Active;
                var items = new List<QuickPickItem<JsonObject>>();
                foreach (var g in DockModel.GroupsOf(_layout.Root))
                {
                    var group = g;
                    string GroupName(MessageCatalog m) => _panelById[group.Active].Spec.GetTitle(m);
                    if (!string.Equals(group.Id, from.Id, StringComparison.Ordinal))
                    {
                        items.Add(new QuickPickItem<JsonObject>(
                            Id: group.Id,
                            Value: new JsonObject { ["panel"] = panel, ["target"] = new JsonObject { ["group"] = group.Id } },
                            Label: m => m.Format(I18nKeys.DockMoveInto, ("group", GroupName(m)))));
                    }
                    if (!string.Equals(group.Id, from.Id, StringComparison.Ordinal) || group.Panels.Length > 1)
                    {
                        foreach (var side in Sides)
                        {
                            var s = side;
                            var sideId = SideId(s);
                            items.Add(new QuickPickItem<JsonObject>(
                                Id: $"{group.Id}:{sideId}",
                                Value: new JsonObject
                                {
                                    ["panel"] = panel,
                                    ["target"] = new JsonObject { ["group"] = group.Id, ["edge"] = sideId },
                                },
                                Label: m => m.Format("dock", BesideKey(s), ("group", GroupName(m)))));
                        }
                    }
                }
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.DockMoveWhere),
                    Items: items));
                return picked && value is not null ? (true, value) : (false, null);
            },
        });

        Task<JsonNode?> CycleTab(int by)
        {
            var g = FocusedGroup();
            if (g is null || _layout is null) return Task.FromResult<JsonNode?>(null);
            var at = g.Panels.IndexOf(g.Active, 0, StringComparer.Ordinal) + by;
            var next = g.Panels[(at + g.Panels.Length) % g.Panels.Length];
            Change(DockModel.Activate(_layout, next));
            AskFocus(next, UiInputModality.Keyboard);
            return Task.FromResult<JsonNode?>(null);
        }

        registry.Register(new EditorCommand(
            Id: "dock.next-tab",
            Title: static m => m.Get(I18nKeys.DockNextTab),
            Run: (_, _) => CycleTab(1)));

        registry.Register(new EditorCommand(
            Id: "dock.previous-tab",
            Title: static m => m.Get(I18nKeys.DockPreviousTab),
            Run: (_, _) => CycleTab(-1)));

        registry.Register(new EditorCommand(
            Id: "panel.focus-next",
            Title: static m => m.Get(I18nKeys.DockFocusNext),
            Run: (_, _) =>
            {
                _options.Surface()?.CyclePanels(back: false);
                return Task.FromResult<JsonNode?>(null);
            }));

        registry.Register(new EditorCommand(
            Id: "panel.focus-previous",
            Title: static m => m.Get(I18nKeys.DockFocusPrevious),
            Run: (_, _) =>
            {
                _options.Surface()?.CyclePanels(back: true);
                return Task.FromResult<JsonNode?>(null);
            }));

        foreach (var dp in _options.Panels)
        {
            var spec = dp.Spec;
            registry.Register(new EditorCommand(
                Id: $"panel.focus.{spec.Id}",
                Title: m => spec.GetTitle(m),
                Run: (_, _) =>
                {
                    if (_layout is null) return Task.FromResult<JsonNode?>(null);
                    Change(DockModel.OpenPanel(_layout, spec.Id, HomeOf));
                    AskFocus(spec.Id, UiInputModality.Keyboard);
                    return Task.FromResult<JsonNode?>(null);
                })
            {
                Checked = _ => _layout is not null && DockModel.GroupOf(_layout, spec.Id) is not null,
            });
        }
    }

    /// <summary>Computes the drop target and preview at window coordinates <paramref name="at"/> for dragged <paramref name="panel"/>.</summary>
    internal DockTarget? FindDropTarget(string panel, (double X, double Y) at) => DropAt(panel, at)?.Target;

    public void Dispose()
    {
        lock (_saveLock)
        {
            _disposed = true;
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
    }

    private PanelHome HomeOf(string id) =>
        _panelById.TryGetValue(id, out var dp) ? dp.Spec.Home : PanelHome.Center;

    private int TierOf(DockGroup g) =>
        _fits.TryGetValue(g.Id, out var fit) ? fit.Tier : 0;

    private string? FocusedPanel() => _options.Surface()?.FocusedPanel();

    private DockGroup? FocusedGroup() =>
        _layout is null
            ? null
            : DockModel.GroupOf(_layout, FocusedPanel() ?? DockModel.FlexPanel) ??
              DockModel.GroupOf(_layout, DockModel.FlexPanel);

    private LaidOutUiNode? Find(string key) => _options.Surface()?.Tree.FindKey(key);

    private DockPreview? DragOver()
    {
        var s = _options.Surface();
        var drag = s?.State.Drag;
        if (s is null || drag?.TargetId is null) return null;
        return string.Equals(s.Tree.FindLayout(drag.TargetId)?.Node.Key, "dock", StringComparison.Ordinal)
            ? DockPreview.FromJson(drag.Feedback)
            : null;
    }

    private void AskFocus(string panel, UiInputModality modality, bool start = false) =>
        _pendingFocus = new PendingFocus(panel, modality, _options.Surface()?.State.FocusedId, start);

    private void Change(DockLayout next, bool same = false)
    {
        if (ReferenceEquals(next, _layout) && !same) return;
        _layout = next;
        _provisional = false;
        _options.Rebuild();
        ScheduleSave();
    }

    // Captures the target store and text on the calling (frame) thread, so a project switch before the timer fires cannot redirect the write.
    private void ScheduleSave()
    {
        var store = _options.Store?.Invoke();
        if (store is null || _layout is null || _unreadable) return;
        var text = DockModel.ToToml(_layout, Applied);
        lock (_saveLock)
        {
            if (_disposed) return;
            _pendingSave = (store, text);
            _saveTimer ??= new Timer(OnSaveTimer, null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(Math.Max(0, _options.SaveDelayMs), Timeout.Infinite);
        }
    }

    private void Unreadable(string reason)
    {
        _unreadable = true;
        CancelSave();
        _options.Toast(new EditorToast(ToastKind.Error, static m => m.Format(I18nKeys.ShellFileUnreadable, ("file", "layout.toml")), Detail: reason));
    }

    private void CancelSave()
    {
        lock (_saveLock)
        {
            _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _pendingSave = null;
        }
    }

    private void OnSaveTimer(object? _)
    {
        (ILayoutStore Store, string Text)? save;
        lock (_saveLock)
        {
            if (_disposed) return;
            save = _pendingSave;
            _pendingSave = null;
        }
        if (save is { } s) EditorAsync.Track(s.Store.WriteAsync(s.Text), "dock.save");
    }

    private double GroupMin(IEnumerable<string> panels, DockAxis axis)
    {
        var max = 0.0;
        foreach (var id in panels)
        {
            if (!_panelById.TryGetValue(id, out var dp)) continue;
            var v = axis == DockAxis.Row ? dp.Spec.MinWidth : dp.Spec.MinHeight;
            if (v > max) max = v;
        }
        return max;
    }

    private double NodeMin(DockNode node, DockAxis axis)
    {
        if (node is DockGroup g) return GroupMin(g.Panels, axis);
        var split = (DockSplit)node;
        if (split.Axis == axis)
        {
            var sum = DockModel.Gap * Math.Max(0, split.Children.Length - 1);
            foreach (var c in split.Children) sum += NodeMin(c, axis);
            return sum;
        }
        var max = 0.0;
        foreach (var c in split.Children)
        {
            var v = NodeMin(c, axis);
            if (v > max) max = v;
        }
        return max;
    }

    private DockDrop? DropAt(string panel, (double X, double Y) at)
    {
        var dockEntry = Find("dock");
        if (_layout is null || dockEntry is null || !_panelById.TryGetValue(panel, out var dp))
            return null;

        var dock = RectOf(dockEntry);
        var minW = (double)dp.Spec.MinWidth;
        var minH = (double)dp.Spec.MinHeight;

        var side = DockSide.Left;
        var depth = at.X - dock.X;
        var rightDepth = dock.X + dock.Width - at.X;
        if (rightDepth < depth) { depth = rightDepth; side = DockSide.Right; }
        var topDepth = at.Y - dock.Y;
        if (topDepth < depth) { depth = topDepth; side = DockSide.Top; }
        var bottomDepth = dock.Y + dock.Height - at.Y;
        if (bottomDepth < depth) { depth = bottomDepth; side = DockSide.Bottom; }

        if (depth < DockModel.EdgeBand && _layout.Maximized is null)
        {
            var row = side is DockSide.Left or DockSide.Right;
            var size = Math.Max(row ? minW : minH, By4((row ? dock.Width : dock.Height) / 5.0));
            return new DockDrop(
                new DockEdgeTarget(side, size),
                new DockPreview(
                    IsLine: false,
                    X: side == DockSide.Right ? dock.X + dock.Width - size : dock.X,
                    Y: side == DockSide.Bottom ? dock.Y + dock.Height - size : dock.Y,
                    Width: row ? size : dock.Width,
                    Height: row ? dock.Height : size));
        }

        var from = DockModel.GroupOf(_layout, panel);
        foreach (var g in DockModel.GroupsOf(_layout.Root))
        {
            var entry = Find($"island-{g.Id}");
            if (entry is null) continue;
            var r = RectOf(entry);
            if (!Within(r, at)) continue;

            var sameGroup = from is not null && string.Equals(from.Id, g.Id, StringComparison.Ordinal);
            var alone = sameGroup && g.Panels.Length == 1;
            var strip = Find($"tabs-{g.Id}");
            if (strip is not null && at.Y < strip.Y + strip.Height)
            {
                var tabs = new List<LaidOutUiNode>(g.Panels.Length);
                foreach (var p in g.Panels)
                {
                    var tabNode = Find($"tab-{p}");
                    if (tabNode is not null) tabs.Add(tabNode);
                }
                var index = 0;
                foreach (var tabNode in tabs)
                {
                    if (tabNode.X + tabNode.Width / 2.0 < at.X) index++;
                }
                var x = index < tabs.Count
                    ? tabs[index].X
                    : tabs.Count > 0 ? tabs[^1].X + tabs[^1].Width : r.X;
                return new DockDrop(
                    new DockTabsTarget(g.Id, index),
                    new DockPreview(IsLine: true, X: x - 1.0, Y: strip.Y + 4.0, Width: 0.0, Height: strip.Height - 8.0));
            }

            var zone = DockModel.DropZoneAt(r, at.X, at.Y);
            if (zone == DockZone.Center)
            {
                if (sameGroup || r.Width < minW || r.Height < minH) return null;
                return new DockDrop(
                    new DockTabsTarget(g.Id, g.Panels.Length),
                    new DockPreview(IsLine: false, X: r.X, Y: r.Y, Width: r.Width, Height: r.Height));
            }
            if (alone) return null;
            var row = zone is DockZone.Left or DockZone.Right;
            var span = row ? r.Width : r.Height;
            var size = DockModel.HalfOf(span, DockModel.Gap);
            var rest = g.Panels.Where(p => !string.Equals(p, panel, StringComparison.Ordinal));
            var restMin = GroupMin(rest, row ? DockAxis.Row : DockAxis.Column);
            if (size < (row ? minW : minH) || span - size - DockModel.Gap < restMin) return null;
            var preview = DockModel.ZonePreview(r, zone, DockModel.Gap);
            var splitSide = zone switch
            {
                DockZone.Left => DockSide.Left,
                DockZone.Right => DockSide.Right,
                DockZone.Top => DockSide.Top,
                _ => DockSide.Bottom,
            };
            return new DockDrop(
                new DockSplitTarget(g.Id, splitSide, size, span),
                new DockPreview(IsLine: false, X: preview.X, Y: preview.Y, Width: preview.Width, Height: preview.Height));
        }

        return null;
    }

    private static double[] LaidOutSizes(DockSplit node, double total)
    {
        var fixedSum = DockModel.Gap * Math.Max(0, node.Children.Length - 1);
        for (var i = 0; i < node.Children.Length; i++)
        {
            if (!DockModel.Flexes(node.Children[i], node.Children))
                fixedSum += node.Children[i].Size;
        }
        var result = new double[node.Children.Length];
        for (var i = 0; i < node.Children.Length; i++)
        {
            result[i] = DockModel.Flexes(node.Children[i], node.Children)
                ? total - fixedSum
                : node.Children[i].Size;
        }
        return result;
    }

    private void Resize(DockLayout from, DockSplit split, int[] path, int boundary, double total, double delta)
    {
        var mins = new double[split.Children.Length];
        for (var i = 0; i < split.Children.Length; i++)
            mins[i] = NodeMin(split.Children[i], split.Axis);
        var sizes = DockModel.DragBoundary(LaidOutSizes(split, total), mins, boundary, delta);
        Change(DockModel.SetSizes(from, path, sizes));
    }

    private UiNode[] BuildSplitters(BuildContext ctx, DockSplit node, int[] path)
    {
        var t = ctx.Tokens;
        var row = node.Axis == DockAxis.Row;
        var n = node.Children.Length;
        var flexAt = -1;
        for (var k = 0; k < n; k++)
        {
            if (DockModel.Flexes(node.Children[k], node.Children)) { flexAt = k; break; }
        }
        var pathPrefix = string.Join('.', path);
        var result = new UiNode[Math.Max(0, n - 1)];

        for (var i = 0; i < n - 1; i++)
        {
            var boundary = i;
            var offset = DockModel.Gap * i;
            for (var j = 0; j <= i; j++) offset += node.Children[j].Size;
            var fromEnd = DockModel.Gap * (n - 2 - i);
            for (var j = i + 1; j < n; j++) fromEnd += node.Children[j].Size;

            var placeBeforeFlex = flexAt > i;
            var hot = string.Create(CultureInfo.InvariantCulture, $"{pathPrefix}/{i}");

            double TotalOf(string nodeId)
            {
                var parent = _options.Surface()?.Tree.FindLayout(nodeId)?.Parent;
                return parent is null ? 0.0 : (row ? parent.Width : parent.Height);
            }

            var style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = row && placeBeforeFlex ? offset + 1.0 : (!row ? 0.0 : null),
                Right = row && !placeBeforeFlex ? fromEnd + 1.0 : null,
                Top = !row && placeBeforeFlex ? offset + 1.0 : (row ? 0.0 : null),
                Bottom = !row && !placeBeforeFlex ? fromEnd + 1.0 : null,
                Width = row ? DockModel.Gap / 2.0 : DimensionValue.Percent(100),
                Height = row ? DimensionValue.Percent(100) : DockModel.Gap / 2.0,
                Cursor = row ? "ew-resize" : "ns-resize",
                Background = string.Equals(_restingOn, hot, StringComparison.Ordinal)
                    ? t.Color.Border.Strong
                    : UiColor.Transparent,
            };

            result[i] = new UiNode
            {
                Key = string.Create(CultureInfo.InvariantCulture, $"splitter-{i}"),
                Role = UiRole.Separator,
                Focusable = true,
                HitSlop = 3.0,
                Style = style,
                Variants = new UiVariants
                {
                    Press = new UiPaintStyle { Background = t.Color.Accent.Base },
                    FocusVisible = new UiPaintStyle { Background = t.Color.Accent.Base },
                },
                HoverIntent = new UiHoverIntent(SplitterHoverMs, () =>
                {
                    _restingOn = hot;
                    _options.Rebuild();
                }),
                OnPointerLeave = () =>
                {
                    if (!string.Equals(_restingOn, hot, StringComparison.Ordinal)) return;
                    _restingOn = null;
                    _options.Rebuild();
                },
                OnPointerDown = e =>
                {
                    if (_layout is not null) _resizing = new ResizeDrag(_layout, node, TotalOf(e.NodeId));
                },
                OnDrag = e =>
                {
                    if (_resizing is null) return;
                    var delta = row ? e.X - e.StartX : e.Y - e.StartY;
                    Resize(_resizing.Layout, _resizing.Split, path, boundary, _resizing.Total, delta);
                },
                OnPointerUp = _ => _resizing = null,
                OnKeyDown = e =>
                {
                    var sign = e.Key == (row ? "ArrowLeft" : "ArrowUp") ? -1
                        : e.Key == (row ? "ArrowRight" : "ArrowDown") ? 1
                        : 0;
                    if (sign == 0 || _layout is null) return;
                    e.Stop();
                    Resize(_layout, node, path, boundary, TotalOf(e.NodeId), sign * DockModel.KeyStep);
                },
            };
        }

        return result;
    }

    private MenuEntry[] BuildPanelMenu(string panel)
    {
        var g = _layout is null ? null : DockModel.GroupOf(_layout, panel);
        if (_layout is null || g is null || !_panelById.TryGetValue(panel, out var dp))
            return [];
        var hasOthers = g.Panels.Any(p => !string.Equals(p, panel, StringComparison.Ordinal) && _panelById.TryGetValue(p, out var other) && other.Spec.Closable);
        var moveItems = DockModel.GroupsOf(_layout.Root)
            .Where(o => !string.Equals(o.Id, g.Id, StringComparison.Ordinal))
            .Select(o => (MenuEntry)new MenuCommand(
                Command: "panel.move-to",
                Key: o.Id,
                Args: new JsonObject { ["panel"] = panel, ["target"] = new JsonObject { ["group"] = o.Id } },
                Label: m => _panelById[o.Active].Spec.GetTitle(m)))
            .ToArray();

        return
        [
            new MenuCommand(
                Command: "dock.close-tab",
                Args: new JsonObject { ["panel"] = panel },
                DisabledReason: dp.Spec.Closable ? null : static m => m.Get(I18nKeys.DockNotClosable)),
            new MenuCommand(
                Command: "dock.close-other-tabs",
                Args: new JsonObject { ["panel"] = panel },
                DisabledReason: hasOthers ? null : static m => m.Get(I18nKeys.DockNoOtherTabs)),
            MenuEntry.Separator,
            new MenuCommand(
                Command: "dock.toggle-maximize",
                Args: new JsonObject { ["panel"] = panel }),
            new MenuSubmenu(
                Submenu: "move-to",
                Title: static m => m.Get(I18nKeys.DockMovePanel),
                Items: moveItems),
        ];
    }

    private UiNode? BuildIndicator(BuildContext ctx, string groupId, bool focused, bool inTab)
    {
        var hasMark = _marks.TryGetValue(groupId, out var mark);
        if (inTab == hasMark) return null;
        var t = ctx.Tokens;
        return new UiNode
        {
            Key = "indicator",
            LayoutTransition = true,
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Bottom = 0.0,
                Left = hasMark ? mark.X + 8.0 : 8.0,
                Right = hasMark ? null : 8.0,
                Width = hasMark ? Math.Max(0.0, mark.Width - 16.0) : null,
                Height = t.Stroke.Indicator,
                Radius = t.Stroke.Indicator / 2.0,
                Background = focused ? t.Color.Accent.Base : t.Color.Text.Tertiary,
            },
        };
    }

    private UiNode BuildTab(BuildContext ctx, DockGroup g, string panel, bool focused)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var p = _panelById[panel].Spec;
        var active = string.Equals(g.Active, panel, StringComparison.Ordinal);
        var title = p.GetTitle(msg);
        var play = p.FollowsPlay ? _options.Play() : PlayState.Stopped;
        var iconOnly = !active && TierOf(g) > 0;

        var children = new List<UiNode>(5)
        {
            EditorControls.IconNode("icon", p.Icon, t.Size.Icon,
                new UiStyle { Color = active ? t.Color.Text.Secondary : t.Color.Text.Tertiary }),
        };

        if (!iconOnly)
        {
            children.Add(new UiNode
            {
                Key = "title",
                Text = new UiText(title, EditorControls.TextStyleOf(active ? t.Type.BodyStrong : t.Type.Body)),
                Style = new UiStyle { Color = active ? t.Color.Text.Primary : t.Color.Text.Secondary },
            });
        }

        if (play != PlayState.Stopped)
        {
            children.Add(new UiNode
            {
                Key = "play",
                Style = new UiStyle
                {
                    Width = 6.0,
                    Height = 6.0,
                    Radius = 3.0,
                    Background = t.Color.Text.Secondary,
                },
            });
        }

        if (p.Closable)
        {
            var closeButton = EditorControls.IconButton(t, new IconButtonSpec(
                Key: "close",
                Icon: IconName.Close,
                Size: 16.0,
                Glyph: t.Size.IconXs,
                Tooltip: ctx.CommandTooltip("dock.close-tab"),
                OnClick: _ => Close(panel)));
            children.Add(closeButton with { Style = (closeButton.Style ?? UiStyle.Empty) with { Color = null } });
        }

        if (active && BuildIndicator(ctx, g.Id, focused, inTab: true) is { } indicator)
            children.Add(indicator);

        return new UiNode
        {
            Key = $"tab-{panel}",
            Role = UiRole.Tab,
            Name = play == PlayState.Stopped ? title : msg.Format(I18nKeys.DockShowsPlay, ("panel", title)),
            States = new UiStates { Selected = active },
            Tooltip = iconOnly ? new UiTooltip(title) : null,
            Style = new UiStyle
            {
                Position = PositionMode.Relative,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexShrink = 0.0,
                Gap = 6.0,
                Padding = new Edges(0.0, p.Closable ? 8.0 : 12.0, 0.0, 12.0),
                Color = active ? t.Color.Text.Tertiary : UiColor.Transparent,
            },
            Variants = new UiVariants
            {
                Hover = new UiPaintStyle
                {
                    Color = t.Color.Text.Tertiary,
                    Background = active ? null : t.Color.State.Hover,
                },
            },
            Children = children,
            Drag = new UiDrag(() => DragPayloads.Tab(panel, title)),
            OnRightClick = e =>
            {
                if (_layout is not null) Change(DockModel.Activate(_layout, panel));
                _options.Menus.Context(BuildPanelMenu(panel), e.X, e.Y, e.Keyboard);
            },
            HoverIntent = new UiHoverIntent(
                t.Motion.Delay.DragSwitch,
                () =>
                {
                    if (_layout is not null) Change(DockModel.Activate(_layout, panel));
                },
                DuringDrag: true),
            OnClick = e =>
            {
                if (e.Button == 1) { Close(panel); return; }
                if (e.ClickCount == 2) { Maximize(g.Id); return; }
                if (_layout is not null) Change(DockModel.Activate(_layout, panel));
            },
        };
    }

    private UiNode BuildIsland(BuildContext ctx, DockGroup g, string? focus)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var shown = _panelById[g.Active];
        var bare = shown.Spec.Bare;
        var focused = string.Equals(focus, g.Active, StringComparison.Ordinal);
        var maximized = string.Equals(_layout?.Maximized, g.Id, StringComparison.Ordinal);
        var actionTitle = msg.Get(maximized ? I18nKeys.DockRestore : I18nKeys.DockMaximize);

        var stripChildren = new List<UiNode>(g.Panels.Length + 1);
        foreach (var p in g.Panels) stripChildren.Add(BuildTab(ctx, g, p, focused));
        if (BuildIndicator(ctx, g.Id, focused, inTab: false) is { } stripIndicator)
            stripChildren.Add(stripIndicator);

        var actions = new List<UiNode>();
        if (shown.Content.Actions(ctx) is { Count: > 0 } panelActions)
            actions.AddRange(panelActions);

        if (TierOf(g) == 2)
        {
            var menuHandlers = _options.Menus.Button(() =>
                g.Panels.Select(p => (MenuEntry)new MenuCommand(
                    Command: $"panel.focus.{p}",
                    Checked: () => string.Equals(g.Active, p, StringComparison.Ordinal))).ToArray());
            actions.Add(EditorControls.IconButton(t, new IconButtonSpec(
                Key: "tabs-menu",
                Icon: IconName.ChevronDown,
                Tooltip: new UiTooltip(msg.Get(I18nKeys.DockMoreTabs)),
                OnClick: menuHandlers.OnClick,
                OnPointerDown: menuHandlers.OnPointerDown,
                OnPointerMove: menuHandlers.OnPointerMove,
                OnPointerUp: menuHandlers.OnPointerUp)));
        }

        var maxTooltip = ctx.CommandTooltip("dock.toggle-maximize") with { Title = actionTitle };
        actions.Add(EditorControls.IconButton(t, new IconButtonSpec(
            Key: "maximize",
            Icon: maximized ? IconName.RestorePanel : IconName.MaximizePanel,
            Tooltip: maxTooltip,
            Color: focused || maximized || string.Equals(_hovered, g.Id, StringComparison.Ordinal)
                ? null
                : UiColor.Transparent,
            OnClick: _ => Maximize(g.Id))));

        var moreHandlers = _options.Menus.Button(() => BuildPanelMenu(g.Active));
        actions.Add(EditorControls.IconButton(t, new IconButtonSpec(
            Key: "more",
            Icon: IconName.More,
            Tooltip: new UiTooltip(msg.Get(I18nKeys.DockMoreActions)),
            OnClick: moreHandlers.OnClick,
            OnPointerDown: moreHandlers.OnPointerDown,
            OnPointerMove: moreHandlers.OnPointerMove,
            OnPointerUp: moreHandlers.OnPointerUp)));

        var bodyKey = $"body-{g.Active}";
        UiNode bodyContent;
        if (ctx.Ui is not null)
        {
            var s = _options.Surface();
            var box = s?.Tree.FindKey(bodyKey);
            var memoDeps = new PanelMemoDeps(
                ctx.Tokens,
                ctx.Messages,
                shown.Content.Version,
                _options.Shared?.Invoke() ?? 0,
                _options.Play(),
                focused,
                s?.State.Drag?.TargetId,
                box?.Width,
                box?.Height);
            bodyContent = ctx.Ui.Memo(
                _panelBoundaryKeys[shown.Spec.Id],
                in memoDeps,
                () => shown.Content.Build(ctx));
        }
        else
        {
            bodyContent = shown.Content.Build(ctx);
        }

        return new UiNode
        {
            Key = $"island-{g.Id}",
            Role = UiRole.Group,
            Name = shown.Spec.GetTitle(msg),
            Panel = g.Active,
            OnPointerEnter = () =>
            {
                _hovered = g.Id;
                _options.Rebuild();
            },
            OnPointerLeave = () =>
            {
                if (!string.Equals(_hovered, g.Id, StringComparison.Ordinal)) return;
                _hovered = null;
                _options.Rebuild();
            },
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                Radius = t.Size.Island.Radius,
                Overflow = OverflowMode.Clip,
                Background = bare ? null : t.Color.Surface.Panel,
            },
            Children =
            [
                new UiNode
                {
                    Key = $"tabs-{g.Id}",
                    Role = UiRole.TabList,
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        Height = t.Size.Tab,
                        FlexShrink = 0.0,
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "strip",
                            Style = new UiStyle
                            {
                                Position = PositionMode.Relative,
                                FlexDirection = FlexDirection.Row,
                                FlexGrow = 1.0,
                                FlexShrink = 1.0,
                                MinWidth = 0.0,
                                Overflow = OverflowMode.Clip,
                            },
                            Children = stripChildren,
                        },
                        new UiNode
                        {
                            Key = "actions",
                            Style = new UiStyle
                            {
                                FlexDirection = FlexDirection.Row,
                                AlignItems = AlignItems.Center,
                                Gap = 4.0,
                                Padding = Edges.Symmetric(0.0, 4.0),
                            },
                            Children = actions,
                        },
                    ],
                },
                new UiNode
                {
                    Key = bodyKey,
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        FlexBasis = 0.0,
                        MinHeight = 0.0,
                        FlexDirection = FlexDirection.Column,
                        Radius = bare ? t.Size.Island.Radius : null,
                        Overflow = bare ? OverflowMode.Clip : null,
                        Background = bare ? t.Color.Surface.Panel : null,
                    },
                    Children = [bodyContent],
                },
            ],
        };
    }

    private UiNode BuildNode(BuildContext ctx, DockNode node, int[] path, string? focus)
    {
        if (node is DockGroup g) return BuildIsland(ctx, g, focus);
        var split = (DockSplit)node;
        var row = split.Axis == DockAxis.Row;
        var max = _layout?.Maximized;
        bool HoldsMax(DockNode n) => max is not null && DockModel.GroupsOf(n).Any(x => string.Equals(x.Id, max, StringComparison.Ordinal));

        var children = new List<UiNode>(split.Children.Length * 2);
        for (var i = 0; i < split.Children.Length; i++)
        {
            var childPath = new int[path.Length + 1];
            Array.Copy(path, childPath, path.Length);
            childPath[path.Length] = i;
            var child = split.Children[i];
            var ui = BuildNode(ctx, child, childPath, focus);
            if (max is not null)
            {
                children.Add(HoldsMax(child) ? Fill(ui) : ui with { Visible = false });
            }
            else if (DockModel.Flexes(child, split.Children))
            {
                var baseStyle = ui.Style ?? UiStyle.Empty;
                children.Add(ui with
                {
                    Style = baseStyle with
                    {
                        FlexGrow = 1.0,
                        FlexBasis = 0.0,
                        MinWidth = row ? 0.0 : baseStyle.MinWidth,
                        MinHeight = row ? baseStyle.MinHeight : 0.0,
                    },
                });
            }
            else
            {
                var baseStyle = ui.Style ?? UiStyle.Empty;
                children.Add(ui with
                {
                    Style = baseStyle with
                    {
                        FlexShrink = 0.0,
                        Width = row ? child.Size : baseStyle.Width,
                        Height = row ? baseStyle.Height : child.Size,
                    },
                });
            }
        }
        if (max is null)
            children.AddRange(BuildSplitters(ctx, split, path));

        var firstGroupId = DockModel.GroupsOf(split).FirstOrDefault()?.Id ?? "root";
        return new UiNode
        {
            Key = $"split-{firstGroupId}",
            Style = new UiStyle
            {
                FlexDirection = row ? FlexDirection.Row : FlexDirection.Column,
                Gap = DockModel.Gap,
                Position = PositionMode.Relative,
            },
            Children = children,
        };
    }

    private void Maximize(string groupId)
    {
        if (_layout is not null) Change(DockModel.ToggleMaximize(_layout, groupId));
    }

    private void Close(string panel)
    {
        if (_layout is not null && _panelById.TryGetValue(panel, out var dp) && dp.Spec.Closable)
            Change(DockModel.ClosePanel(_layout, panel));
    }

    private void Ensure(UiTree tree, Func<double, double> dockHeight)
    {
        var known = tree.Width > 0.0;
        if (_base.Kind != LayoutBaseKind.Preset)
            _base = new LayoutBase(LayoutBaseKind.Preset, "default");
        var preset = LayoutPresetExtensions.TryParseId(_base.Id, out var parsed) ? parsed : LayoutPreset.Default;
        _layout = DockModel.PresetLayout(
            preset,
            known ? tree.Width : 1600.0,
            dockHeight(known ? tree.Height : 900.0));
        _applied = _layout.Root;
        _provisional = !known;
    }

    private bool FocusIn(UiSurface s, string panel, UiInputModality modality)
    {
        var focusedId = s.State.FocusedId;
        var tab = _pendingFocus?.Tab;
        if (tab is not null
                ? !string.Equals(focusedId, tab, StringComparison.Ordinal)
                : string.Equals(s.FocusedPanel(), panel, StringComparison.Ordinal) &&
                  !string.Equals(focusedId, _pendingFocus?.From, StringComparison.Ordinal))
        {
            _pendingFocus = null;
            return true;
        }
        var g = _layout is null ? null : DockModel.GroupOf(_layout, panel);
        var island = g is null ? null : s.Tree.FindKey($"island-{g.Id}");
        if (island is null || !string.Equals(island.Node.Panel, panel, StringComparison.Ordinal))
            return tab is not null;

        var prefix = $"{island.Id}/";
        foreach (var entry in s.Tree.PaintList)
        {
            if (entry.Id.StartsWith(prefix, StringComparison.Ordinal) && entry.Node.DefaultFocus)
            {
                s.Focus(entry.Id, modality);
                _pendingFocus = null;
                return true;
            }
        }
        var fallback = s.Tree.FindKey($"tab-{panel}");
        if (fallback is null) return false;
        if (tab is null) s.Focus(fallback.Id, modality);
        if (_pendingFocus is not null) _pendingFocus.Tab = fallback.Id;
        return true;
    }

    private string BuildDrawnSignature(string? focused, DockPreview? preview, ImmutableArray<DockGroup> groups)
    {
        var sb = new StringBuilder();
        sb.Append(focused ?? "<none>").Append('|');
        if (preview is { } p)
            sb.Append(CultureInfo.InvariantCulture, $"{p.IsLine}:{p.X:R},{p.Y:R},{p.Width:R},{p.Height:R}");
        sb.Append('|');
        foreach (var g in groups)
        {
            sb.Append(g.Id).Append('=').Append(TierOf(g));
            if (_marks.TryGetValue(g.Id, out var m))
                sb.Append(CultureInfo.InvariantCulture, $"@{m.X:R},{m.Width:R}");
            sb.Append(';');
        }
        return sb.ToString();
    }

    private static string ArrangementOf(DockNode node)
    {
        var sb = new StringBuilder();
        WriteArrangement(node, sb);
        return sb.ToString();
    }

    private static void WriteArrangement(DockNode node, StringBuilder sb)
    {
        if (node is DockGroup g)
        {
            sb.Append(CultureInfo.InvariantCulture, $"G({g.Id},{g.Size:R},[");
            for (var i = 0; i < g.Panels.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(g.Panels[i]);
            }
            sb.Append("])");
            return;
        }
        var split = (DockSplit)node;
        sb.Append(CultureInfo.InvariantCulture, $"S({(split.Axis == DockAxis.Row ? 'R' : 'C')},{split.Size:R},[");
        for (var i = 0; i < split.Children.Length; i++)
        {
            if (i > 0) sb.Append(',');
            WriteArrangement(split.Children[i], sb);
        }
        sb.Append("])");
    }

    private static DockRect RectOf(LaidOutUiNode e) => new(e.X, e.Y, e.Width, e.Height);

    private static bool Within(DockRect r, (double X, double Y) at) =>
        at.X >= r.X && at.Y >= r.Y && at.X < r.X + r.Width && at.Y < r.Y + r.Height;

    private static double By4(double v) => Math.Round(v / 4.0, MidpointRounding.AwayFromZero) * 4.0;

    private static UiNode Fill(UiNode ui) => ui with
    {
        Style = (ui.Style ?? UiStyle.Empty) with { FlexGrow = 1.0, FlexBasis = 0.0, MinWidth = 0.0 },
    };

    private static DockSide ParseSide(string side) => side switch
    {
        "left" => DockSide.Left,
        "right" => DockSide.Right,
        "top" => DockSide.Top,
        "bottom" => DockSide.Bottom,
        _ => throw new ArgumentException($"Unknown dock side \"{side}\".", nameof(side)),
    };

    private static string SideId(DockSide side) => side switch
    {
        DockSide.Left => "left",
        DockSide.Right => "right",
        DockSide.Top => "top",
        DockSide.Bottom => "bottom",
        _ => throw new ArgumentOutOfRangeException(nameof(side), side, null),
    };

    private static string BesideKey(DockSide side) => side switch
    {
        DockSide.Left => "moveLeftOf",
        DockSide.Right => "moveRightOf",
        DockSide.Top => "moveAbove",
        DockSide.Bottom => "moveBelow",
        _ => throw new ArgumentOutOfRangeException(nameof(side), side, null),
    };
}
