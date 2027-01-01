using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Hierarchy;

/// <summary>Configuration options for <see cref="HierarchyPanel"/>.</summary>
public sealed record HierarchyPanelOptions(
    ISelectionStore Selection,
    AppSession Main,
    AppSession Game,
    Func<AppSession> World,
    Func<UiSurface?> Surface,
    IMenuController Menus,
    Func<Task<EntityAddPoint>> AddPoint,
    Action Rebuild,
    Action RequestFrame,
    Action<EditorToast> Toast,
    Func<ILayoutStore?>? Store = null,
    Func<Task<JsonObject>>? MakeGround = null,
    Action? TakeBrush = null);

/// <summary>
/// The Hierarchy tree panel: collapsible entity rows, <c>t:&lt;Component&gt;</c> and keyword filtering
/// keeping ancestor chains, virtualized scrolling, multi-select, inline rename, <c>icicle.SceneInstance</c>
/// derived subtree read-only protection, drag-and-drop reparenting via <see cref="HierarchyDnd"/>,
/// render hiding sync, and all <c>hierarchy.*</c> / <c>entity.*</c> commands (except <c>entity.move-to</c> in <see cref="DndCommands"/>).
/// </summary>
public sealed partial class HierarchyPanel : IEditorPanel
{
    private const string PanelId = PanelIds.Hierarchy;
    private const string TreeKey = "hierarchy-tree";
    private const string FilterKey = "hierarchy-filter";
    private const double Inset = 4.0 + 8.0;

    [GeneratedRegex(@"(^|\s)t:", RegexOptions.CultureInvariant)]
    private static partial Regex TypeTokenRegex();

    private static readonly char[] Whitespace = [' ', '\t', '\r', '\n'];

    private readonly HierarchyPanelOptions _options;
    private readonly RowSet _open;
    private readonly RowSet _hidden;
    private readonly Dictionary<AppSession, EntityIndex> _followed = new(ReferenceEqualityComparer.Instance);
    private readonly EntityCommands _entityCommands;
    private readonly EditorList<string> _list;
    private readonly PanelFilter _filter;
    private readonly HierarchyDnd _dnd;

    private EditorCommandRegistry? _registry;
    private int _openVersion;
    private readonly EditorFile _file;
    private string? _hovered;
    private HashSet<string>? _derivedComponents;
    private Task<JsonNode?>? _schemaRead;
    private string? _revealed;
    private double _rowHeight = 24.0;
    private double _indent = 16.0;
    private int _version;
    private string _frameSig = string.Empty;
    private Selection<string>? _frameSelection;
    private (AppSession? App, EntityIndex? Index, int Version) _hiddenFor;
    private ulong[] _hides = [];

    private (EntityIndex Index, int OpenVersion, string Filter, ComponentIcons Icons, IReadOnlyList<HierarchyRow> Rows)? _cachedView;

    public int Version => _version;

    public HierarchyPanel(HierarchyPanelOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _open = new RowSet(options.Main, options.Game, options.World);
        _hidden = new RowSet(options.Main, options.Game, options.World);
        _file = new EditorFile(new EditorFileOptions(
            "hierarchy.toml",
            () => EditorFileStore.Of(options.Store?.Invoke()),
            ReadOpen,
            () => new JsonObject { ["expanded"] = JsonUtil.StringArray([.. _open.SceneIds.Order(StringComparer.Ordinal)]) },
            options.Toast));

        options.Main.OnReplaced(() => _followed.Remove(options.Main));
        if (!ReferenceEquals(options.Main, options.Game))
            options.Game.OnReplaced(() => _followed.Remove(options.Game));

        _entityCommands = new EntityCommands(new EntityCommandOptions(
            World: options.World,
            Surface: options.Surface,
            Menus: options.Menus,
            AddPoint: options.AddPoint,
            MakeGround: options.MakeGround,
            TakeBrush: options.TakeBrush));

        _list = new EditorList<string>(new EditorListOptions<string>(
            Panel: PanelId,
            Key: TreeKey,
            Rows: () => Rows().Select(static r => r.Key).ToArray(),
            Get: () => _options.Selection.Current,
            Set: Select,
            Surface: options.Surface,
            Rebuild: Invalidate,
            RequestFrame: options.RequestFrame,
            Comparer: StringComparer.Ordinal,
            Activate: _ => RunButton("viewport.frame-selection"),
            Menus: options.Menus,
            Menu: BuildContextMenu,
            Rename: new InlineRenameSpec<string>(
                Label: static m => m.Get(I18nKeys.HierarchyRename),
                Name: static id => SelectionIds.TryParseEntityNumber(id, out _) ? string.Empty : id,
                Commit: (entity, name) => EditorAsync.Track(_registry?.RunAsync(
                    "entity.rename",
                    new JsonObject { ["entity"] = entity, ["name"] = name },
                    CommandSource.Button,
                    interactive: false), "cmd:entity.rename"))));

        _filter = new PanelFilter(new PanelFilterOptions(
            Panel: PanelId,
            Key: FilterKey,
            Name: static m => m.Get(I18nKeys.HierarchyFilter),
            Surface: options.Surface,
            Rebuild: Invalidate,
            FocusList: () => _list.FocusList()));

        bool KeyHeld(string code) => _options.Surface()?.State.PressedKeys.Contains(code) == true;
        _dnd = new HierarchyDnd(new HierarchyDndOptions(
            Rows: () => Rows().Select(ToDropRow).ToArray(),
            Pointer: PointerAt,
            Selection: () => Rows()
                .Where(r => _options.Selection.Current.Contains(r.Key, StringComparer.Ordinal))
                .Select(static r => r.Key)
                .ToArray(),
            Select: ids => Select(SelectionOps.Of(ids, comparer: StringComparer.Ordinal)),
            Shift: () => KeyHeld("ShiftLeft") || KeyHeld("ShiftRight"),
            Copy: () => KeyHeld("ControlLeft") || KeyHeld("ControlRight"),
            Run: (id, args) => _registry is null
                ? Task.FromResult(CommandOutcome.Failure(CommandErrorCodes.UnknownCommand, id))
                : _registry.RunAsync(id, args, CommandSource.Drop, interactive: false),
            Group: (label, body) => _registry is null
                ? Task.CompletedTask
                : _registry.GroupAsync(label, CommandSource.Drop, run => body((id, args) => run(id, args))),
            AcceptAssets: () => ReferenceEquals(_options.World(), _options.Main)));

        if (options.Selection is SelectionModel model)
            model.Changed += Invalidate;
    }

    /// <summary>Exposes the dynamic <c>Create ▸</c> submenu entries for the main menu bar.</summary>
    public IReadOnlyList<MenuEntry> CreateMenu() => _entityCommands.CreateMenu();

    /// <summary>When focused with an active filter, returns the Scene Ids of visible rows for Select All / Invert.</summary>
    public IReadOnlyList<string>? Shown()
    {
        var s = _options.Surface();
        if (string.IsNullOrWhiteSpace(_filter.Text) ||
            s is null ||
            !string.Equals(s.FocusedPanel(), PanelId, StringComparison.Ordinal))
        {
            return null;
        }
        return Rows()
            .Where(static r => r.SceneId is not null)
            .Select(static r => r.SceneId!)
            .ToArray();
    }

    /// <summary>Returns the current flattened visible rows (useful for inspection and tests).</summary>
    public IReadOnlyList<HierarchyRow> CurrentRows() => Rows();

    /// <summary>
    /// Resets expanded/hidden/copied state and reloads persisted expanded Scene Ids from <see cref="HierarchyPanelOptions.Store"/>.
    /// </summary>
    public async Task OpenedAsync()
    {
        _open.Clear();
        _openVersion++;
        _hidden.Clear();
        _filter.Text = string.Empty;
        _entityCommands.Opened();
        _cachedView = null;

        await _file.LoadAsync();
        Invalidate();
    }

    /// <inheritdoc />
    public Task FlushAsync() => _file.FlushAsync();

    private void ReadOpen(JsonObject doc)
    {
        if (doc["expanded"] is not JsonArray expanded) return;
        foreach (var item in expanded)
        {
            if (JsonNodeHelpers.TryGetString(item, out var key)) _open.Set(key, true);
        }
        _openVersion++;
    }

    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        _rowHeight = t.Size.Row;
        _indent = t.Size.Indent;

        var index = _options.World().LastIndex;
        var shown = index is null ? [] : Rows(index);
        var (drop, dragged) = DropOver();
        var filtered = !string.IsNullOrWhiteSpace(_filter.Text);

        UiNode body;
        if (index is null)
        {
            body = new UiNode { Key = "hierarchy-empty", Style = new UiStyle { FlexGrow = 1.0 } };
        }
        else if (shown.Count == 0)
        {
            IReadOnlyList<UiNode> actions = filtered
                ? []
                :
                [
                    EditorControls.CommandLink(ctx, "entity.create-empty", id => RunButton(id)),
                    EditorControls.CommandLink(ctx, "panel.focus.assets", id => RunButton(id), msg.Get(I18nKeys.CommonAddFromAssets)),
                ];
            body = _list.Node(EditorControls.EmptyState(
                ctx,
                TreeKey,
                msg.Get(filtered ? I18nKeys.HierarchyNoMatches : I18nKeys.HierarchyEmpty),
                actions: actions) with
            {
                Name = msg.Get(I18nKeys.PanelsHierarchy),
            });
        }
        else
        {
            var vlist = UiTree.VirtualList(
                key: TreeKey,
                count: shown.Count,
                rowHeight: t.Size.Row,
                row: i =>
                {
                    var r = shown[i];
                    return BuildRow(ctx, r,
                        into: drop is { Kind: HierarchyDropKind.Into } && drop.Row == i,
                        isDragged: dragged.Contains(r.Key));
                },
                style: new UiStyle { FlexGrow = 1.0, FlexBasis = 0.0, MinHeight = 0.0, Padding = new Edges(0.0, 0.0, 8.0, 0.0) },
                label: i => NameOf(msg, shown[i]));

            body = _list.Node(vlist with
            {
                Role = UiRole.Tree,
                Name = msg.Get(I18nKeys.PanelsHierarchy),
                Drop = _dnd.ListDrop,
            }, HandleTreeKey);
        }

        var children = new List<UiNode>(3) { BuildToolbar(ctx), body };
        if (drop is { Kind: HierarchyDropKind.Line } lineDrop)
            children.Add(BuildInsertionLine(ctx, lineDrop));

        return new UiNode
        {
            Key = PanelId,
            Style = new UiStyle
            {
                Position = PositionMode.Relative,
                FlexGrow = 1.0,
                FlexDirection = FlexDirection.Column,
                MinHeight = 0.0,
            },
            Children = children,
        };
    }

    public IReadOnlyList<UiNode> Actions(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return
        [
            EditorControls.IconButton(ctx.Tokens, new IconButtonSpec(
                Key: "hierarchy-create",
                Icon: IconName.Add,
                Tooltip: ctx.CommandTooltip("entity.create-empty"),
                OnClick: _ => RunButton("entity.create-empty"))),
        ];
    }

    public void Frame(PanelFrame frame)
    {
        var app = _options.World();
        EditorAsync.Track(app.IndexAsync(), "hierarchy.index");
        var index = FollowIndex(app);
        var s = _options.Surface();

        var (drop, dragged) = DropOver();
        var focused = string.Equals(s?.FocusedPanel(), PanelId, StringComparison.Ordinal);
        var sel = _options.Selection.Current;
        var sig = string.Create(CultureInfo.InvariantCulture,
            $"{focused}|{index?.GetHashCode() ?? 0}|{(index is null ? 0 : app.Icons.GetHashCode())}|{drop?.ToJson().ToJsonString()}|{string.Join(',', dragged)}");
        // The selection is compared by value instead of joined into the signature, so a large unchanged selection stays free.
        var sameSelection = ReferenceEquals(sel, _frameSelection) || sel.SequenceEquals(_frameSelection, StringComparer.Ordinal);
        if (!sameSelection || !string.Equals(sig, _frameSig, StringComparison.Ordinal))
        {
            _frameSig = sig;
            _frameSelection = sel;
            Invalidate();
        }

        if (index is null) return;
        var active = sel.Active;
        if (!string.Equals(active, _revealed, StringComparison.Ordinal) &&
            (active is null || Reveal(active)))
        {
            _revealed = active;
        }
        _list.Frame();

        var read = app.OnceAsync("registry.schema");
        if (!ReferenceEquals(read, _schemaRead))
        {
            _schemaRead = read;
            EditorAsync.Track(ObserveSchemaAsync(read), "hierarchy.schema");
        }
        LeaseRenderHiding(app, index);
    }

    /// <summary>Registers all <c>entity.*</c> and <c>hierarchy.*</c> commands owned by the Hierarchy panel.</summary>
    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;
        _entityCommands.Register(commands);

        var filterArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["text"] = JsonSchemaValidator.StringSchema(),
        });
        var entitiesArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["entities"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
        });
        var renameArgs = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = JsonSchemaValidator.StringSchema(),
                ["name"] = JsonSchemaValidator.StringSchema(),
            },
            required: ["entity", "name"]);

        commands.Register(new EditorCommand(
            Id: "hierarchy.filter",
            Title: static m => m.Get(I18nKeys.CommandsHierarchyFilter),
            Run: async (ctx, args) =>
            {
                if (args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["text"], out var text))
                {
                    _filter.Text = text;
                    Invalidate();
                }
                await _filter.FocusAsync(commands, ctx.Source);
                return null;
            })
        {
            ParamsSchema = filterArgs,
        });

        commands.Register(new EditorCommand(
            Id: "hierarchy.toggle-hidden",
            Title: static m => m.Get(I18nKeys.CommandsHierarchyToggleHidden),
            Run: (ctx, args) =>
            {
                IReadOnlyList<string> keys;
                if (args is JsonObject obj && obj["entities"] is JsonArray arr)
                {
                    var list = new List<string>(arr.Count);
                    foreach (var item in arr)
                    {
                        if (JsonNodeHelpers.TryGetString(item, out var s)) list.Add(s);
                    }
                    keys = list;
                }
                else
                {
                    keys = ctx.Selection.Current.Ids;
                }
                var hide = keys.Any(k => !_hidden.Has(k));
                foreach (var k in keys) _hidden.Set(k, hide);
                Invalidate();
                _options.RequestFrame();
                return Task.FromResult<JsonNode?>(new JsonObject { ["hidden"] = JsonUtil.StringArray(_hidden.Keys) });
            })
        {
            Icon = IconName.Hidden,
            ParamsSchema = entitiesArgs,
        });

        commands.Register(new EditorCommand(
            Id: "entity.rename",
            Title: static m => m.Get(I18nKeys.CommandsEntityRename),
            Run: async (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var entity = obj["entity"]!.GetValue<string>();
                var name = obj["name"]!.GetValue<string>();
                if (IsInstancePart(entity))
                    throw new InvalidOperationException($"\"{entity}\" is part of a Scene Instance and cannot be renamed.");

                await ctx.CallAsync(ctx.World, "world.apply", new JsonObject
                {
                    ["ops"] = new JsonArray((JsonNode)new JsonObject
                    {
                        ["op"] = "insert",
                        ["entity"] = entity,
                        ["components"] = new JsonObject { ["icicle.SceneId"] = name },
                    }),
                });
                var cur = ctx.Selection.Current;
                if (string.Equals(_options.World().Id, ctx.World, StringComparison.Ordinal) && cur.Contains(entity, StringComparer.Ordinal))
                    ctx.Selection.Set(SelectionOps.WithRenamed(cur, id => string.Equals(id, entity, StringComparison.Ordinal) ? name : id, StringComparer.Ordinal));
                return null;
            })
        {
            ParamsSchema = renameArgs,
            // A Shortcut shows no reason, so there the command itself says why not.
            Enabled = ctx => ctx is not { Interactive: true, Source: not CommandSource.Key } ? null
                : ctx.Selection.Current.Active is not { } active ? static m => m.Get(I18nKeys.CommandsRequiresSelection)
                : IsInstancePart(active) ? static m => m.Get(I18nKeys.CommandsRequiresOwnName)
                : null,
            Ask = async ctx =>
            {
                var active = ctx.Selection.Current.Active;
                if (active is null) return (false, null);
                if (IsInstancePart(active))
                {
                    ctx.Status(static m => m.Get(I18nKeys.CommandsInstancePartKeepsName));
                    return (false, null);
                }
                await commands.RunAsync("panel.focus.hierarchy", null, ctx.Source, interactive: false);
                StartRename(active);
                return (false, null);
            },
        });
    }

    // The Scene of an instance gives its parts their names.
    private bool IsInstancePart(string id) =>
        _options.World().LastIndex is { } index && index.EntityOf(id) is { } entity && index.Promoted(entity) != entity;

    private async Task ObserveSchemaAsync(Task<JsonNode?> read)
    {
        try
        {
            var result = await read as JsonObject;
            if (!ReferenceEquals(read, _schemaRead)) return;
            if (result?["components"] is JsonObject comps)
            {
                var reg = new HashSet<string>(StringComparer.Ordinal);
                var drv = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (name, val) in comps)
                {
                    reg.Add(name);
                    if (val is JsonObject co &&
                        co["x-icicle"] is JsonObject x &&
                        JsonNodeHelpers.TryGetBool(x["derived"], out var isDerived) &&
                        isDerived)
                    {
                        drv.Add(name);
                    }
                }
                if (result["resources"] is JsonObject resources) reg.UnionWith(resources.Select(static r => r.Key));
                _entityCommands.Registered = reg;
                _derivedComponents = drv;
            }
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("hierarchy.schema", ex);
            if (ReferenceEquals(read, _schemaRead)) _schemaRead = null;
        }
    }

    private EntityIndex? FollowIndex(AppSession app)
    {
        var index = app.LastIndex;
        if (index is null) return null;
        if (!_followed.TryGetValue(app, out var prev) || !ReferenceEquals(prev, index))
        {
            _followed[app] = index;
            if (prev is not null)
            {
                _hidden.Follow(prev, index);
                if (_open.Follow(prev, index)) OpenChanged();
            }
        }
        return index;
    }

    private IReadOnlyList<HierarchyRow> Rows(EntityIndex? known = null)
    {
        var index = known ?? FollowIndex(_options.World());
        if (index is null) return [];
        var icons = _options.World().Icons;
        if (_cachedView is { } cached &&
            ReferenceEquals(cached.Index, index) &&
            cached.OpenVersion == _openVersion &&
            string.Equals(cached.Filter, _filter.Text, StringComparison.Ordinal) &&
            ReferenceEquals(cached.Icons, icons))
        {
            return cached.Rows;
        }
        var built = HierarchyRows.Build(index, k => _open.Has(k), _filter.Text, icons);
        _cachedView = (index, _openVersion, _filter.Text, icons, built);
        return built;
    }

    private void SetOpen(IReadOnlyList<string> keys, bool to)
    {
        var changed = false;
        foreach (var k in keys) changed = _open.Set(k, to) || changed;
        if (!changed) return;
        OpenChanged();
        Invalidate();
    }

    private void OpenChanged()
    {
        _openVersion++;
        _file.Save();
    }

    private static List<string> SubtreeKeys(EntityIndex index, ulong entity)
    {
        var list = new List<string>();
        void Visit(ulong e)
        {
            list.Add(index.IdOf(e));
            foreach (var c in index.ChildrenOf(e)) Visit(c);
        }
        Visit(entity);
        return list;
    }

    private void Toggle(HierarchyRow row, bool deep)
    {
        var index = _options.World().LastIndex;
        if (index is null) return;
        SetOpen(deep ? SubtreeKeys(index, row.Entity) : [row.Key], row.Fold != HierarchyFold.Open);
    }

    private void Select(Selection<string> next)
    {
        var chosen = SelectionOps.Of(next.Ids, next.Active, StringComparer.Ordinal);
        _revealed = chosen.Active;
        var args = new JsonObject { ["entities"] = JsonUtil.StringArray(chosen.Ids) };
        if (chosen.Active is not null) args["active"] = chosen.Active;
        if (_registry is not null)
            EditorAsync.Track(_registry.RunAsync("selection.set", args, CommandSource.Button, interactive: false), "cmd:selection.set");
        else
            _options.Selection.Set(chosen);
        Invalidate();
    }

    private bool Reveal(string id)
    {
        var index = _options.World().LastIndex;
        var entity = index?.EntityOf(id);
        if (index is null || !entity.HasValue) return false;
        var ancestors = new List<string>();
        for (var a = index.ParentOf(entity.Value); a.HasValue; a = index.ParentOf(a.Value))
            ancestors.Add(index.IdOf(a.Value));
        SetOpen(ancestors, true);
        _list.Reveal(id);
        return true;
    }

    private void StartRename(string id)
    {
        Reveal(id);
        if (!Rows().Any(r => string.Equals(r.Key, id, StringComparison.Ordinal)))
            _filter.Text = string.Empty;
        _list.StartRename(id);
    }

    private static DropRow ToDropRow(HierarchyRow r) =>
        new(r.Key, r.Depth, r.Fold != HierarchyFold.Closed, r.Instance, r.Derived);

    private DropPointer? PointerAt((double X, double Y) at)
    {
        var s = _options.Surface();
        var tree = s?.Tree.FindKey(TreeKey);
        if (s is null || tree is null) return null;
        var (_, scrollY) = s.Tree.ScrollPosition(tree.Id);
        var top = at.Y - tree.Y + scrollY;
        var count = Rows().Count;
        var row = Math.Clamp((int)Math.Floor(top / _rowHeight), 0, count);
        return new DropPointer(row, top / _rowHeight - row, at.X - (tree.X + Inset), _indent);
    }

    private (HierarchyDrop? Drop, HashSet<string> Dragged) DropOver()
    {
        var s = _options.Surface();
        var drag = s?.State.Drag;
        if (s is null || drag is null) return (null, new HashSet<string>(StringComparer.Ordinal));
        var over = drag.TargetId is not null && string.Equals(drag.TargetId, s.Tree.FindKey(TreeKey)?.Id, StringComparison.Ordinal);
        var drop = over ? HierarchyDrop.FromJson(drag.Feedback) : null;
        var entities = DragPayloads.EntitiesOf(drag.Payload);
        var dragged = entities is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(entities.SceneIds, StringComparer.Ordinal);
        return (drop, dragged);
    }

    private IReadOnlyList<MenuEntry> BuildContextMenu(string? row)
    {
        var create = new MenuSubmenu("create", static m => m.Get(I18nKeys.MenusCreate), _entityCommands.CreateMenu());
        if (row is null)
            return [create, new MenuCommand("entity.paste")];
        return
        [
            create,
            MenuEntry.Separator,
            new MenuCommand("entity.rename"),
            new MenuCommand("entity.duplicate"),
            new MenuCommand("entity.delete"),
            MenuEntry.Separator,
            new MenuCommand("entity.copy"),
            new MenuCommand("entity.paste"),
            new MenuCommand("entity.paste-as-child"),
            MenuEntry.Separator,
            new MenuCommand("entity.move-to"),
            new MenuCommand("entity.unparent"),
            MenuEntry.Separator,
            new MenuCommand("hierarchy.toggle-hidden", new JsonObject { ["entities"] = JsonUtil.StringArray([row]) }),
            new MenuCommand("entity.move-to-view"),
            new MenuCommand("viewport.frame-selection"),
            MenuEntry.Separator,
            new MenuCommand("entity.copy-scene-id"),
        ];
    }

    private UiNode BuildRow(BuildContext ctx, HierarchyRow r, bool into, bool isDragged)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var background = _list.Background(t, r.Key);
        var selected = background.HasValue;
        var name = NameOf(msg, r);
        var isHidden = _hidden.Has(r.Key);
        var showEye = isHidden || selected || string.Equals(_hovered, r.Key, StringComparison.Ordinal);

        var label = _list.RenameBox(ctx, r.Key, caption: false, new UiStyle
        {
            FlexGrow = 1.0,
            Height = t.Size.Control - 4.0,
        }) ?? new UiNode
        {
            Key = "name",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexShrink = 1.0,
                MinWidth = 0.0,
                Color = r.Context || r.SceneId is null || r.Derived ? t.Color.Text.Tertiary : null,
            },
            Text = new UiText(name, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true),
        };

        var chevron = new UiNode
        {
            Key = "chevron",
            Style = new UiStyle
            {
                Width = 16.0,
                Height = 16.0,
                FlexShrink = 0.0,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Color = t.Color.Text.Tertiary,
            },
            Children = r.Fold == HierarchyFold.None
                ? []
                : [EditorControls.IconNode("icon", r.Fold == HierarchyFold.Open ? IconName.ChevronDown : IconName.ChevronRight, t.Size.IconSm)],
            OnPointerDown = r.Fold == HierarchyFold.None ? null : static e => e.Stop(),
            OnClick = r.Fold == HierarchyFold.None ? null : e =>
            {
                e.Stop();
                Toggle(r, (e.Modifiers & InputModifier.Shift) != 0);
            },
        };

        var bodyKids = new List<UiNode>(5)
        {
            chevron,
            EditorControls.IconNode("kind", r.Icon, t.Size.Icon, new UiStyle
            {
                FlexShrink = 0.0,
                Margin = new Edges(0.0, 4.0, 0.0, 0.0),
                Color = r.Instance
                    ? t.Color.AssetType.Scene
                    : selected ? t.Color.Text.Primary : t.Color.Text.Secondary,
            }),
            label,
        };
        if (r.HasOverrides)
        {
            bodyKids.Add(new UiNode
            {
                Key = "override-badge",
                Name = msg.Get(I18nKeys.HierarchySceneOverrides),
                Tooltip = new UiTooltip(msg.Get(I18nKeys.HierarchySceneOverrides)),
                Style = new UiStyle
                {
                    Width = 6.0,
                    Height = 6.0,
                    FlexShrink = 0.0,
                    Radius = 3.0,
                    Background = t.Color.Accent.Base,
                },
            });
        }
        if (showEye)
        {
            var eyeBtn = EditorControls.IconButton(t, new IconButtonSpec(
                Key: "eye",
                Icon: isHidden ? IconName.Hidden : IconName.Visible,
                Tooltip: ctx.CommandTooltip("hierarchy.toggle-hidden"),
                Color: isHidden ? t.Color.Text.Tertiary : null,
                Size: t.Size.ControlSm,
                OnPointerDown: static e => e.Stop(),
                OnClick: e =>
                {
                    e.Stop();
                    RunButton("hierarchy.toggle-hidden", new JsonObject { ["entities"] = JsonUtil.StringArray([r.Key]) });
                }));
            bodyKids.Add(eyeBtn with
            {
                States = new UiStates { Checked = isHidden ? UiCheckedState.Checked : UiCheckedState.Unchecked },
            });
        }

        return _list.Row(r.Key, new UiNode
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"row-{r.Entity}"),
            Role = UiRole.TreeItem,
            Name = name,
            States = r.Fold == HierarchyFold.None ? null : new UiStates { Expanded = r.Fold == HierarchyFold.Open },
            Tooltip = r.SceneId is null
                ? new UiTooltip(name, Description: msg.Get(I18nKeys.HierarchyNoSceneId))
                : null,
            Style = new UiStyle { Padding = Edges.Symmetric(0.0, 4.0) },
            Children =
            [
                new UiNode
                {
                    Key = "body",
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Gap = 4.0,
                        Padding = new Edges(0.0, 8.0, 0.0, 8.0 + r.Depth * t.Size.Indent),
                        Radius = t.Radius.Sm,
                        Background = into ? t.Color.Accent.Muted : background,
                        Border = into ? new UiBorder(t.Stroke.Hairline, t.Color.Accent.Base) : null,
                        Color = isDragged ? t.Color.Text.Tertiary : t.Color.Text.Primary,
                    },
                    Variants = EditorControls.RowHover(t, background),
                    Children = bodyKids,
                },
            ],
            OnPointerEnter = () =>
            {
                _hovered = r.Key;
                Invalidate();
            },
            OnPointerLeave = () =>
            {
                if (string.Equals(_hovered, r.Key, StringComparison.Ordinal))
                {
                    _hovered = null;
                    Invalidate();
                }
            },
            Drag = r.SceneId is not null ? _dnd.RowDrag(ToDropRow(r), r.SceneId) : null,
            HoverIntent = r.Fold == HierarchyFold.Closed
                ? new UiHoverIntent(t.Motion.Delay.DragExpand, () => SetOpen([r.Key], true), DuringDrag: true)
                : null,
        });
    }

    private UiNode BuildInsertionLine(BuildContext ctx, HierarchyDrop drop)
    {
        var s = _options.Surface();
        var tree = s?.Tree.FindKey(TreeKey);
        var panel = s?.Tree.FindKey(PanelId);
        if (s is null || tree is null || panel is null)
            return new UiNode { Key = "insertion-line" };
        var (_, scrollY) = s.Tree.ScrollPosition(tree.Id);
        var x = tree.X - panel.X + Inset + drop.Depth * _indent;
        var y = tree.Y - panel.Y + drop.Boundary * _rowHeight - scrollY;
        return HierarchyDnd.InsertionLine(ctx.Tokens, x, y, Math.Max(0.0, tree.X - panel.X + tree.Width - 4.0 - x));
    }

    private static string NameOf(MessageCatalog msg, HierarchyRow row) =>
        row.SceneId ?? msg.Format(I18nKeys.HierarchyUnnamed, ("entity", row.Entity));

    private bool HandleTreeKey(UiKeyEvent e, string id, int at)
    {
        _ = id;
        var shown = Rows();
        if (at < 0 || at >= shown.Count) return false;
        var r = shown[at];
        var deep = (e.Modifiers & InputModifier.Shift) != 0;
        var ctrl = (e.Modifiers & InputModifier.Control) != 0;

        if (e.Key == "ArrowRight" && !ctrl)
        {
            if (r.Fold == HierarchyFold.Closed || (deep && r.Fold == HierarchyFold.Open))
                Toggle(r with { Fold = HierarchyFold.Closed }, deep);
            else if (r.Fold == HierarchyFold.Open && at + 1 < shown.Count)
                _list.Go(shown[at + 1].Key);
            return true;
        }
        if (e.Key == "ArrowLeft" && !ctrl)
        {
            if (r.Fold == HierarchyFold.Open || (deep && r.Fold == HierarchyFold.Closed))
                Toggle(r with { Fold = HierarchyFold.Open }, deep);
            else
            {
                for (var i = at - 1; i >= 0; i--)
                {
                    if (shown[i].Depth < r.Depth)
                    {
                        _list.Go(shown[i].Key);
                        break;
                    }
                }
            }
            return true;
        }
        if (e.Key == "Enter" && e.Modifiers == InputModifier.None)
        {
            RunButton("viewport.frame-selection");
            return true;
        }
        return false;
    }

    private List<string> ComponentFilterTypes()
    {
        var index = _options.World().LastIndex;
        if (index is null) return [];
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in index.Order)
        {
            foreach (var c in index.ComponentsOf(e))
            {
                if (_derivedComponents?.Contains(c) == true) continue;
                set.Add(HierarchyRows.ShortName(c));
            }
        }
        var list = set.ToList();
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private UiNode BuildToolbar(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var handlers = _options.Menus.Button(() =>
        {
            var words = _filter.Text.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
            return ComponentFilterTypes().Select(type =>
            {
                var word = $"t:{type}";
                var on = words.Contains(word, StringComparer.Ordinal);
                var next = on
                    ? string.Join(' ', words.Where(w => !string.Equals(w, word, StringComparison.Ordinal)))
                    : string.Join(' ', words.Append(word));
                return (MenuEntry)new MenuCommand(
                    Command: "hierarchy.filter",
                    Args: new JsonObject { ["text"] = next },
                    Key: type,
                    Label: _ => type,
                    Checked: () => on);
            }).ToArray();
        });

        return new UiNode
        {
            Key = "hierarchy-toolbar",
            Role = UiRole.Toolbar,
            Name = msg.Get(I18nKeys.HierarchyFilter),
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
                _filter.Node(ctx),
                EditorControls.IconButton(t, new IconButtonSpec(
                    Key: "filter-type",
                    Icon: IconName.Filter,
                    Tooltip: new UiTooltip(msg.Get(I18nKeys.HierarchyFilterType)),
                    On: TypeTokenRegex().IsMatch(_filter.Text),
                    OnClick: handlers.OnClick,
                    OnPointerDown: handlers.OnPointerDown,
                    OnPointerMove: handlers.OnPointerMove,
                    OnPointerUp: handlers.OnPointerUp)),
            ],
        };
    }

    private void LeaseRenderHiding(AppSession app, EntityIndex index)
    {
        // Rebuilds the hidden subtree list only when the App, its index, or the hidden set changed.
        var state = (app, index, _hidden.Version);
        if (state != _hiddenFor)
        {
            _hiddenFor = state;
            var hides = new List<ulong>();
            void AddBelow(ulong e)
            {
                hides.Add(e);
                foreach (var c in index.ChildrenOf(e)) AddBelow(c);
            }
            foreach (var key in _hidden.Keys)
            {
                if (index.EntityOf(key) is { } e) AddBelow(e);
            }
            _hides = [.. hides];
        }
        app.LeaseApp(PanelIds.Hierarchy).Hide(_hides);
    }

    private void RunButton(string id, JsonNode? args = null) =>
        EditorAsync.Track(_registry?.RunAsync(id, args, CommandSource.Button, interactive: true), $"cmd:{id}");

    private void Invalidate()
    {
        _version++;
        _options.Rebuild();
    }

}
