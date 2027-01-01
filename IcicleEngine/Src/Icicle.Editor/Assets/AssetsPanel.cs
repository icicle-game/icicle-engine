using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Timeline;
using Icicle.Editor.Undo;
using Icicle.Gpu;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Assets;

/// <summary>Configuration options for <see cref="AssetsPanel"/>.</summary>
public sealed record AssetsPanelOptions(
    AppSession Main,
    AssetCatalogue Assets,
    Func<MessageCatalog> Messages,
    Func<UiSurface?> Surface,
    IMenuController Menus,
    Action Rebuild,
    Action RequestFrame,
    Action<EditorToast> Toast,
    Action<Selection<string>>? Changed = null,
    Func<string, bool>? Can = null,
    Func<string?>? ProjectName = null,
    Func<IReadOnlyList<string>, string, Task>? ImportFiles = null,
    Func<ILayoutStore?>? Store = null,
    Func<string, IGpuTexture?>? ThumbnailTexture = null,
    Func<string, bool>? EditedInInspector = null);

/// <summary>
/// The Assets browser panel: breadcrumb + folder navigation, virtualized grid/list views,
/// keyword and <c>t:</c> type filters, thumbnail previews, drag-and-drop move/import/place,
/// inline rename, and all <c>assets.*</c> commands (except <c>assets.place</c> / <c>assets.apply-material</c>, owned by <see cref="DndCommands"/>).
/// </summary>
public sealed partial class AssetsPanel : IEditorPanel
{
    private const string PanelId = PanelIds.Assets;
    private const string ItemsKey = "assets-items";
    private const string FilterKey = "assets-filter";
    private const double Gap = 8.0;
    private const double Stripe = 3.0;
    private const double BadgeSize = 18.0;
    private const double TypeColumnWidth = 120.0;
    private const int ThumbMin = 64;
    private const int ThumbMax = 160;
    private const int ThumbStep = 16;

    [GeneratedRegex(@"^[A-Za-z][\w-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptNameRegex();

    private readonly AssetsPanelOptions _options;
    private readonly AssetCatalogue _assets;
    private readonly AssetThumbnails _thumbnails;
    private readonly EditorList<string> _list;
    private readonly PanelFilter _filter;
    private readonly List<string> _back = [];
    private readonly List<string> _forward = [];

    private EditorCommandRegistry? _registry;
    private List<string> _made = [];
    private (string Assets, string Code)? _dirs;
    private string _folder = string.Empty;
    private string _view = "grid";
    private readonly EditorFile _file;
    private int _thumb = ThumbMin;
    private AssetOrder _sort = AssetOrder.Name;
    private HashSet<string> _types = new(StringComparer.Ordinal);
    private Selection<string> _selection = SelectionOps.Empty;
    private int _version;
    private string _frameSig = string.Empty;

    private IReadOnlyList<string>? _cachedPaths;
    private string _cachedLocale = string.Empty;
    private string _cachedFolder = string.Empty;
    private string _cachedFilter = string.Empty;
    private int _cachedMutation;
    private int _mutation;
    private IReadOnlyList<AssetEntry>? _cachedEntries;

    public int Version => _version;

    public AssetsPanel(AssetsPanelOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _assets = options.Assets;
        _thumbnails = new AssetThumbnails(options.Main, _assets, Invalidate, sharedTexture: options.ThumbnailTexture);
        _file = new EditorFile(new EditorFileOptions(
            "assets.toml", () => EditorFileStore.Of(options.Store?.Invoke()), ReadView, WriteView, options.Toast));

        _assets.OnChanged(_ =>
        {
            _made = _made.Where(m => !_assets.Paths.Any(p => p.StartsWith(m + "/", StringComparison.Ordinal))).ToList();
            if (!IsFolder(_folder)) _folder = string.Empty;
            _mutation++;
            Invalidate();
        });

        _list = new EditorList<string>(new EditorListOptions<string>(
            Panel: PanelId,
            Key: ItemsKey,
            Rows: () => Entries().Select(static e => e.Path).ToArray(),
            Get: () => _selection,
            Set: Select,
            Surface: _options.Surface,
            Rebuild: Invalidate,
            RequestFrame: _options.RequestFrame,
            Comparer: StringComparer.Ordinal,
            Activate: path => RunButton("assets.open", new JsonObject { ["path"] = path }),
            Menus: _options.Menus,
            Menu: BuildContextMenu,
            Rename: new InlineRenameSpec<string>(
                Label: static m => m.Get(I18nKeys.AssetsFileName),
                Name: EditNameOf,
                Commit: (path, name) => EditorAsync.Track(_registry?.RunAsync(
                    "assets.rename",
                    new JsonObject { ["path"] = path, ["name"] = name },
                    CommandSource.Button,
                    interactive: false), "cmd:assets.rename"))));

        _filter = new PanelFilter(new PanelFilterOptions(
            Panel: PanelId,
            Key: FilterKey,
            Name: static m => m.Get(I18nKeys.AssetsFilter),
            Surface: _options.Surface,
            Rebuild: () =>
            {
                _mutation++;
                Invalidate();
            },
            FocusList: () => _list.FocusList(),
            Clear: () =>
            {
                _types = new HashSet<string>(StringComparer.Ordinal);
                _mutation++;
            }));
    }

    /// <summary>Folder where new/imported assets go by default.</summary>
    public string Folder() => Home();

    /// <summary>Configured Project assets directory when reported by the host.</summary>
    public string? AssetsDir => _dirs?.Assets;

    /// <summary>Currently selected asset and folder paths.</summary>
    public IReadOnlyList<string> Selected() => _selection.Ids;

    /// <summary>Current panel snapshot exposed in <c>editor.state</c>.</summary>
    public EditorAssetsState State() =>
        new(_folder, _view, _sort == AssetOrder.Type ? "type" : "name");

    /// <inheritdoc />
    public void State(JsonObject state)
    {
        state["assetSelection"] = JsonUtil.StringArray(Selected());
        state["assets"] = State().ToJson();
    }

    /// <summary>
    /// Resets panel state and restores persisted project layout preferences from <see cref="AssetsPanelOptions.Store"/>.
    /// </summary>
    public async Task OpenedAsync()
    {
        _made = [];
        _dirs = null;
        _folder = string.Empty;
        _view = "grid";
        _thumb = ThumbMin;
        _sort = AssetOrder.Name;
        _back.Clear();
        _forward.Clear();
        ClearFilter();
        _selection = SelectionOps.Empty;
        var loading = _file.LoadAsync();

        try
        {
            var manifest = (await _options.Main.CallAsync("host.project"))?["manifest"];
            if (JsonNodeHelpers.TryGetString(manifest?["assets"], out var assets) && JsonNodeHelpers.TryGetString(manifest?["code"], out var code))
                _dirs = (assets, code);
        }
        catch (Exception ex)
        {
            // Keep null dirs when host.project is unavailable.
            EditorAsync.ReportIfUnexpected("assets.host_project", ex);
        }

        await loading;
        _mutation++;
        Invalidate();
    }

    /// <inheritdoc />
    public Task FlushAsync() => _file.FlushAsync();

    private void ReadView(JsonObject doc)
    {
        if (JsonNodeHelpers.TryGetString(doc["folder"], out var folder)) _folder = folder;
        if (JsonNodeHelpers.TryGetString(doc["view"], out var view) && view is "grid" or "list") _view = view;
        if (JsonNodeHelpers.TryGetString(doc["sort"], out var sort))
            _sort = sort == "type" ? AssetOrder.Type : AssetOrder.Name;
        if (JsonNodeHelpers.TryGetDouble(doc["thumbnail"], out var size) && size >= ThumbMin && size <= ThumbMax)
            _thumb = (int)(Math.Round(size / ThumbStep, MidpointRounding.AwayFromZero) * ThumbStep);
    }

    private JsonObject WriteView() => new()
    {
        ["folder"] = _folder,
        ["view"] = _view,
        ["sort"] = _sort == AssetOrder.Type ? "type" : "name",
        ["thumbnail"] = _thumb,
    };

    public void Frame(PanelFrame frame)
    {
        _list.Frame();
        var s = _options.Surface();
        var focused = string.Equals(s?.FocusedPanel(), PanelId, StringComparison.Ordinal);
        var dragTarget = s?.State.Drag?.TargetId is { } tid ? s.Tree.FindLayout(tid)?.Node.Key : null;
        var sig = $"{focused}|{dragTarget}";
        if (!string.Equals(sig, _frameSig, StringComparison.Ordinal))
        {
            _frameSig = sig;
            Invalidate();
        }
    }

    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var shown = Entries(msg);
        var filtered = IsFiltering();

        UiNode items;
        if (shown.Count == 0)
        {
            var links = new List<UiNode>(2);
            if (!filtered)
            {
                if (Can("host.import_files") && Can("host.pick_files"))
                    links.Add(EditorControls.CommandLink(ctx, "assets.import", id => RunButton(id), msg.Get(I18nKeys.AssetsImport)));
                if (Can("host.reveal"))
                    links.Add(EditorControls.CommandLink(ctx, "assets.reveal", id => RunButton(id), msg.Get(I18nKeys.AssetsReveal)));
            }
            items = _list.Node(EditorControls.EmptyState(
                ctx,
                ItemsKey,
                msg.Get(filtered ? I18nKeys.AssetsNoMatches : I18nKeys.AssetsEmpty),
                actions: links) with
            {
                Name = msg.Get(I18nKeys.PanelsAssets),
            });
        }
        else
        {
            var virtualNode = _view == "grid"
                ? UiTree.VirtualGrid(
                    key: ItemsKey,
                    count: shown.Count,
                    cellWidth: _thumb + 24.0,
                    cellHeight: _thumb + 42.0,
                    cell: i => BuildTile(ctx, shown[i]),
                    gap: Gap,
                    style: new UiStyle { FlexGrow = 1.0, FlexBasis = 0.0, MinHeight = 0.0 },
                    label: i => SpokenName(msg, shown[i]))
                : UiTree.VirtualList(
                    key: ItemsKey,
                    count: shown.Count,
                    rowHeight: t.Size.Row,
                    row: i => BuildRow(ctx, shown[i]),
                    style: new UiStyle { FlexGrow = 1.0, FlexBasis = 0.0, MinHeight = 0.0 },
                    label: i => SpokenName(msg, shown[i]));

            items = _list.Node(virtualNode with
            {
                Name = msg.Get(I18nKeys.PanelsAssets),
                OnWheel = w =>
                {
                    if ((w.Modifiers & InputModifier.Control) == 0 || w.Dy == 0.0) return;
                    w.Stop();
                    var step = w.Dy < 0.0 ? ThumbStep : -ThumbStep;
                    _thumb = Math.Clamp(_thumb + step, ThumbMin, ThumbMax);
                    _file.Save();
                    Invalidate();
                },
            });
        }

        var bodyKids = new List<UiNode>(2);
        if (_view == "list" && shown.Count > 0)
            bodyKids.Add(BuildListHeader(ctx));
        bodyKids.Add(items);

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
            Drop = _options.ImportFiles is not null ? BuildFolderDrop(Home()) : null,
            OnPointerDown = e =>
            {
                if (e.Button == 3) RunButton("assets.back");
                else if (e.Button == 4) RunButton("assets.forward");
            },
            Children =
            [
                BuildToolbar(ctx),
                new UiNode
                {
                    Key = "assets-body",
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        FlexBasis = 0.0,
                        MinHeight = 0.0,
                        Padding = new Edges(4.0, 12.0, 0.0, 12.0),
                        FlexDirection = FlexDirection.Column,
                    },
                    Children = bodyKids,
                },
            ],
        };
    }

    public IReadOnlyList<UiNode> Actions(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return
        [
            EditorControls.IconButton(ctx.Tokens, new IconButtonSpec(
                Key: "assets-view",
                Icon: _view == "grid" ? IconName.ViewGrid : IconName.ViewList,
                Tooltip: ctx.CommandTooltip("assets.toggle-view"),
                OnClick: _ => RunButton("assets.toggle-view"))),
        ];
    }

    /// <summary>Creates an authored JSON-backed asset file (e.g. <c>.scene</c>, <c>.material</c>, <c>.vfx</c>, <c>.anim</c>).</summary>
    public async Task<string> CreateAuthoredAsync(
        CommandContext ctx,
        string defaultStem,
        string suffix,
        JsonObject json,
        string? name = null,
        string? folder = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(json);
        var trimmed = name?.Trim();
        var stem = !string.IsNullOrEmpty(trimmed)
            ? (AssetId.EndsIn(trimmed, suffix) ? trimmed : trimmed + suffix)
            : defaultStem + suffix;
        var path = Reveal(await _assets.CreateAsync(Join(folder ?? Home(), stem), json));
        if (ctx.Interactive && string.IsNullOrEmpty(trimmed))
            StartRename(path);
        return path;
    }

    /// <summary>Registers all 24 browser-owned <c>assets.*</c> commands into <paramref name="commands"/>.</summary>
    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;

        var pathArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["path"] = JsonSchemaValidator.StringSchema(),
        });
        var pathsArgs = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["paths"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()) },
            required: ["paths"]);
        var optionalPathsArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["paths"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
        });
        var renameArgs = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["path"] = JsonSchemaValidator.StringSchema(),
                ["name"] = JsonSchemaValidator.StringSchema(),
            },
            required: ["path", "name"]);
        var filterArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["text"] = JsonSchemaValidator.StringSchema(),
            ["types"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
        });
        var refArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["ref"] = JsonSchemaValidator.StringSchema(),
        });
        var nameArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["name"] = JsonSchemaValidator.StringSchema(),
        });
        var createAssetArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["name"] = JsonSchemaValidator.StringSchema(),
            ["folder"] = JsonSchemaValidator.StringSchema(),
        });
        var scriptArgs = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["name"] = JsonSchemaValidator.StringSchema() },
            required: ["name"]);
        var moveArgs = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["paths"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
                ["folder"] = JsonSchemaValidator.StringSchema(),
            },
            required: ["paths", "folder"]);
        var importArgs = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["paths"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
                ["folder"] = JsonSchemaValidator.StringSchema(),
            },
            required: ["paths"]);

        Func<MessageCatalog, string>? NeedsAsset() =>
            _selection.IsEmpty ? static m => m.Get(I18nKeys.AssetsRequiresAsset) : null;

        Func<MessageCatalog, string>? NeedsMovable() =>
            NeedsAsset() ?? (_selection.Ids.Any(IsFixed) ? static m => m.Get(I18nKeys.AssetsRequiresMovable) : null);

        async Task OpenCodeAsync(CommandContext ctx, string path)
        {
            if (!Can("host.open_code"))
            {
                Func<MessageCatalog, string> text = static m => m.Get(I18nKeys.CommandsRequiresCodeEditor);
                throw new CommandException(text(MessageCatalog.EnUs), new EditorToast(ToastKind.Info, text));
            }
            await ctx.CallAsync(PanelCatalog.EditedApp, "host.open_code", new JsonObject { ["path"] = path });
        }

        commands.Register(new EditorCommand(
            Id: "assets.open",
            Title: static m => m.Get(I18nKeys.AssetsOpen),
            Run: async (ctx, args) =>
            {
                var path = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["path"], out var p)
                    ? p
                    : _selection.Active;
                if (path is null) return null;
                if (IsFolder(path))
                {
                    ClearFilter();
                    Go(path);
                    return null;
                }
                Select(SelectionOps.Of([path], comparer: StringComparer.Ordinal));
                switch (_assets.KindOf(path))
                {
                    case "icicle.scene":
                        await commands.RunAsync("scene.open", new JsonObject { ["path"] = path }, ctx.Source, ctx.Interactive);
                        break;
                    case "icicle.vfx":
                        await commands.RunAsync("vfx.open", new JsonObject { ["path"] = path }, ctx.Source, interactive: false);
                        break;
                    case "icicle.animationGraph":
                        await commands.RunAsync("animgraph.open", new JsonObject { ["path"] = path }, ctx.Source, interactive: false);
                        break;
                    case CutsceneData.KindId:
                        await commands.RunAsync("timeline.open", new JsonObject { ["path"] = path }, ctx.Source, interactive: false);
                        break;
                    case "icicle.script":
                    case "icicle.shader":
                        await OpenCodeAsync(ctx, path);
                        break;
                    default:
                        if (_options.EditedInInspector?.Invoke(path) == true) await commands.RunAsync("panel.focus.inspector", null, ctx.Source, interactive: false);
                        break;
                }
                return null;
            })
        {
            Icon = IconName.FolderOpen,
            ParamsSchema = (JsonObject)pathArgs.DeepClone(),
        });

        commands.Register(new EditorCommand(
            Id: "assets.select",
            Title: static m => m.Get(I18nKeys.AssetsSelect),
            Run: (_, args) =>
            {
                var chosen = JsonNodeHelpers.Strings(((JsonObject)args!)["paths"]);
                Select(SelectionOps.Of(chosen, comparer: StringComparer.Ordinal));
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = pathsArgs,
        });

        commands.Register(new EditorCommand(
            Id: "assets.parent-folder",
            Title: static m => m.Get(I18nKeys.AssetsParentFolder),
            Run: (_, _) =>
            {
                Go(Paths.FolderOf(_folder));
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Up,
            Enabled = _ => _folder.Length == 0 ? static m => m.Get(I18nKeys.AssetsRequiresFolder) : null,
        });

        commands.Register(new EditorCommand(
            Id: "assets.back",
            Title: static m => m.Get(I18nKeys.AssetsBack),
            Run: (_, _) =>
            {
                var to = _back[^1];
                _back.RemoveAt(_back.Count - 1);
                Go(to, NavOrigin.Back);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Back,
            Enabled = _ => _back.Count == 0 ? static m => m.Get(I18nKeys.AssetsRequiresHistory) : null,
        });

        commands.Register(new EditorCommand(
            Id: "assets.forward",
            Title: static m => m.Get(I18nKeys.AssetsForward),
            Run: (_, _) =>
            {
                var to = _forward[^1];
                _forward.RemoveAt(_forward.Count - 1);
                Go(to, NavOrigin.Forward);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Forward,
            Enabled = _ => _forward.Count == 0 ? static m => m.Get(I18nKeys.AssetsRequiresHistory) : null,
        });

        commands.Register(new EditorCommand(
            Id: "assets.filter",
            Title: static m => m.Get(I18nKeys.AssetsFilterAssets),
            Run: async (ctx, args) =>
            {
                if (args is JsonObject obj)
                {
                    if (JsonNodeHelpers.TryGetString(obj["text"], out var text))
                        _filter.Text = text;
                    if (obj["types"] is JsonArray)
                        _types = new HashSet<string>(JsonNodeHelpers.Strings(obj["types"]), StringComparer.Ordinal);
                    _mutation++;
                }
                await _filter.FocusAsync(commands, ctx.Source);
                return null;
            })
        {
            Icon = IconName.Filter,
            ParamsSchema = filterArgs,
        });

        commands.Register(new EditorCommand(
            Id: "assets.toggle-view",
            Title: static m => m.Get(I18nKeys.AssetsToggleView),
            Run: (_, _) =>
            {
                _view = _view == "grid" ? "list" : "grid";
                _file.Save();
                Invalidate();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.ViewList,
        });

        RegisterSort(commands, AssetOrder.Name, "assets.sort-name", "sortName");
        RegisterSort(commands, AssetOrder.Type, "assets.sort-type", "sortType");

        commands.Register(new EditorCommand(
            Id: "assets.rename",
            Title: static m => m.Get(I18nKeys.AssetsRename),
            Run: async (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var path = obj["path"]!.GetValue<string>();
                var name = obj["name"]!.GetValue<string>();
                if (name.Contains('/', StringComparison.Ordinal))
                    throw new InvalidOperationException($"\"{name}\" is a file name, without folders.");
                var ending = IsFolder(path) ? string.Empty : _assets.Split(path).Extension;
                var bare = ending.Length > 0 && name.EndsWith(ending, StringComparison.Ordinal)
                    ? name[..^ending.Length]
                    : name;
                if (string.IsNullOrWhiteSpace(bare))
                    throw new InvalidOperationException($"\"{name}\" is no file name.");
                var to = Join(Paths.FolderOf(path), bare + ending);
                if (!string.Equals(to, path, StringComparison.Ordinal))
                    await RelocateAsync(ctx, [path], _ => to);
                return new JsonObject { ["path"] = to };
            })
        {
            Icon = IconName.Rename,
            ParamsSchema = renameArgs,
            Enabled = ctx => ctx.Interactive ? NeedsMovable() : null,
            Ask = async ctx =>
            {
                var active = _selection.Active;
                if (active is null) return (false, null);
                await commands.RunAsync("panel.focus.assets", null, ctx.Source, interactive: false);
                StartRename(active);
                return (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "assets.duplicate",
            Title: static m => m.Get(I18nKeys.AssetsDuplicate),
            Run: async (ctx, args) =>
            {
                IReadOnlyList<string> raw = args is JsonObject obj && obj["paths"] is JsonArray ? JsonNodeHelpers.Strings(obj["paths"]) : _selection.Ids;
                var targets = raw.Where(p => !IsFolder(p)).ToList();
                if (targets.Count == 0)
                    throw new InvalidOperationException("Requires at least one asset path to duplicate.");
                var copies = new List<string>(targets.Count);
                foreach (var from in targets) copies.Add(await _assets.DuplicateAsync(from));
                Select(SelectionOps.Of(copies, comparer: StringComparer.Ordinal));
                return new JsonObject { ["paths"] = JsonUtil.StringArray(copies) };
            })
        {
            Icon = IconName.Duplicate,
            ParamsSchema = (JsonObject)optionalPathsArgs.DeepClone(),
            Enabled = ctx => ctx.Interactive ? NeedsAsset() : null,
        });

        commands.Register(new EditorCommand(
            Id: "assets.delete",
            Title: static m => m.Get(I18nKeys.AssetsDelete),
            Run: async (ctx, args) =>
            {
                var gone = args is JsonObject obj && obj["paths"] is JsonArray
                    ? JsonNodeHelpers.Strings(obj["paths"])
                    : _selection.Ids.ToList();
                if (gone.Count == 0)
                    throw new InvalidOperationException("Requires at least one asset path to delete.");
                if (gone.Any(IsFixed))
                    throw new InvalidOperationException("Cannot delete a fixed Project directory.");
                var broken = new JsonArray();
                foreach (var path in gone)
                {
                    if (_made.Contains(path, StringComparer.Ordinal))
                    {
                        _made = _made.Where(m => !string.Equals(m, path, StringComparison.Ordinal)).ToList();
                        _mutation++;
                    }
                    else
                    {
                        var resp = await ctx.CallAsync(PanelCatalog.EditedApp, "asset.delete", new JsonObject { ["path"] = path }) as JsonObject;
                        if (resp?["broken"] is JsonArray br)
                        {
                            foreach (var b in br) broken.Add(b?.DeepClone());
                        }
                    }
                }
                Select(SelectionOps.Empty);
                var count = gone.Count;
                ctx.Status(m => m.Format(I18nKeys.AssetsDeleted, ("n", count)));
                await _assets.RelistAsync();
                return new JsonObject
                {
                    ["deleted"] = JsonUtil.StringArray(gone),
                    ["broken"] = broken,
                };
            })
        {
            Icon = IconName.Delete,
            ParamsSchema = (JsonObject)optionalPathsArgs.DeepClone(),
            Enabled = ctx => ctx.Interactive
                ? NeedsMovable()
                : (_selection.Ids.Any(IsFixed) ? static m => m.Get(I18nKeys.AssetsRequiresMovable) : null),
            Ask = AskDeleteAsync,
        });

        RegisterCopy(commands, refArgs, "assets.copy-id", "copyId", "copiedId", static (a, _) => a.Id);
        RegisterCopy(commands, refArgs, "assets.copy-reference", "copyReference", "copiedReference",
            (a, r) => a.Path is null ? r : _assets.RefOf(a.Kind, a.Path));
        RegisterCopy(commands, refArgs, "assets.copy-path", "copyPath", "copiedPath", static (a, _) => a.Path);

        commands.Register(new EditorCommand(
            Id: "assets.reveal",
            Title: static m => m.Get(I18nKeys.AssetsReveal),
            Run: async (ctx, args) =>
            {
                var path = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["path"], out var p)
                    ? p
                    : (_selection.Active ?? _folder);
                await ctx.CallAsync(PanelCatalog.EditedApp, "host.reveal", new JsonObject { ["path"] = path });
                return null;
            })
        {
            Icon = IconName.Reveal,
            ParamsSchema = (JsonObject)pathArgs.DeepClone(),
            Enabled = _ => Can("host.reveal") ? null : static m => m.Get(I18nKeys.CommandsRequiresFileManager),
        });

        commands.Register(new EditorCommand(
            Id: "assets.import",
            Title: static m => m.Get(I18nKeys.AssetsImport),
            Run: async (_, args) =>
            {
                var obj = (JsonObject)args!;
                var chosen = JsonNodeHelpers.Strings(obj["paths"]);
                var to = JsonNodeHelpers.TryGetString(obj["folder"], out var f) ? f : Home();
                if (_options.ImportFiles is not null)
                    await _options.ImportFiles(chosen, to);
                return null;
            })
        {
            Icon = IconName.Add,
            ParamsSchema = importArgs,
            Enabled = ctx =>
            {
                if (!Can("host.import_files")) return static m => m.Get(I18nKeys.CommandsRequiresFileDialog);
                if (ctx.Interactive && !Can("host.pick_files")) return static m => m.Get(I18nKeys.CommandsRequiresFileDialog);
                return null;
            },
            Ask = async ctx =>
            {
                var picked = await ctx.CallAsync(PanelCatalog.EditedApp, "host.pick_files", new JsonObject { ["multiple"] = true }) as JsonObject;
                var list = JsonNodeHelpers.Strings(picked?["paths"]);
                return list.Count == 0 ? (false, null) : (true, new JsonObject { ["paths"] = JsonUtil.StringArray(list) });
            },
        });

        commands.Register(new EditorCommand(
            Id: "assets.move",
            Title: static m => m.Get(I18nKeys.AssetsMove),
            Run: async (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var chosen = JsonNodeHelpers.Strings(obj["paths"]);
                var to = obj["folder"]!.GetValue<string>();
                var moves = await RelocateAsync(ctx, chosen, from => FreePath(Join(to, Paths.BaseName(from))));
                var arr = new JsonArray();
                foreach (var (f, dest) in moves)
                    arr.Add((JsonNode)new JsonObject { ["from"] = f, ["to"] = dest });
                return new JsonObject { ["moved"] = arr };
            })
        {
            Icon = IconName.Folder,
            ParamsSchema = moveArgs,
            Enabled = ctx => ctx.Interactive ? NeedsMovable() : null,
            Ask = async ctx =>
            {
                var moving = FilesIn(_selection.Ids);
                bool Inside(string f) => moving.Any(p => string.Equals(f, p, StringComparison.Ordinal) || f.StartsWith(p + "/", StringComparison.Ordinal));
                var folders = new HashSet<string>(StringComparer.Ordinal) { string.Empty };
                foreach (var m in _made) folders.Add(m);
                if (_dirs is { } d) { folders.Add(d.Assets); folders.Add(d.Code); }
                foreach (var p in _assets.Paths)
                {
                    var parts = p.Split('/');
                    for (var i = 1; i < parts.Length; i++)
                        folders.Add(string.Join('/', parts[..i]));
                }
                var items = folders
                    .Where(f => !Inside(f) && moving.All(p => IsMovable(p, f)) && moving.Any(p => !string.Equals(Paths.FolderOf(p), f, StringComparison.Ordinal)))
                    .OrderBy(static f => f, StringComparer.Ordinal)
                    .Select(f => new QuickPickItem<JsonObject>(
                        Id: f,
                        Value: new JsonObject { ["paths"] = JsonUtil.StringArray(moving), ["folder"] = f },
                        Label: f.Length == 0 ? static m => m.Get(I18nKeys.PanelsAssets) : _ => f,
                        Icon: IconName.Folder))
                    .ToList();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.AssetsSearchFolders),
                    Items: items));
                return picked && value is not null ? (true, value) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "assets.new-folder",
            Title: static m => m.Get(I18nKeys.AssetsNewFolder),
            Run: (_, args) =>
            {
                var explicitName = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["name"], out var n) ? n : null;
                var path = FreePath(Join(Home(), explicitName ?? "new-folder"));
                Go(Paths.FolderOf(path));
                _made = [.. _made, path];
                _mutation++;
                Select(SelectionOps.Of([path], comparer: StringComparer.Ordinal));
                if (explicitName is null) StartRename(path);
                return Task.FromResult<JsonNode?>(new JsonObject { ["path"] = path });
            })
        {
            Icon = IconName.Folder,
            ParamsSchema = nameArgs,
        });

        commands.Register(new EditorCommand(
            Id: "assets.new-material",
            Title: static m => m.Get(I18nKeys.AssetsNewMaterial),
            Run: async (ctx, args) =>
            {
                var obj = args as JsonObject;
                var name = JsonNodeHelpers.TryGetString(obj?["name"], out var n) ? n : null;
                var folder = JsonNodeHelpers.TryGetString(obj?["folder"], out var f) ? f : null;
                var path = await CreateAuthoredAsync(
                    ctx,
                    "new-material",
                    AssetSuffixes.Material,
                    new JsonObject { ["shadingModel"] = "icicle.pbr@2", ["params"] = new JsonObject() },
                    name,
                    folder);
                return new JsonObject { ["path"] = path };
            })
        {
            Icon = IconName.Material,
            ParamsSchema = (JsonObject)createAssetArgs.DeepClone(),
        });

        commands.Register(new EditorCommand(
            Id: "assets.new-scene",
            Title: static m => m.Get(I18nKeys.AssetsNewScene),
            Run: async (ctx, args) =>
            {
                var obj = args as JsonObject;
                var name = JsonNodeHelpers.TryGetString(obj?["name"], out var n) ? n : null;
                var folder = JsonNodeHelpers.TryGetString(obj?["folder"], out var f) ? f : null;
                var path = await CreateAuthoredAsync(
                    ctx,
                    "new-scene",
                    AssetSuffixes.Scene,
                    new JsonObject { ["format"] = SceneDocument.CurrentFormat, ["entities"] = new JsonArray() },
                    name,
                    folder);
                return new JsonObject { ["path"] = path };
            })
        {
            Icon = IconName.Scene,
            ParamsSchema = (JsonObject)createAssetArgs.DeepClone(),
        });

        commands.Register(new EditorCommand(
            Id: "assets.new-state-tree",
            Title: static m => m.Get(I18nKeys.AssetsNewStateTree),
            Run: async (ctx, args) =>
            {
                var obj = args as JsonObject;
                var name = JsonNodeHelpers.TryGetString(obj?["name"], out var n) ? n : null;
                var folder = JsonNodeHelpers.TryGetString(obj?["folder"], out var f) ? f : null;
                var path = await CreateAuthoredAsync(
                    ctx, "new-state-tree", AssetSuffixes.StateTree, new StateTree([new StateTreeState("idle")]).ToJson(), name, folder);
                return new JsonObject { ["path"] = path };
            })
        {
            Icon = IconName.Hierarchy,
            ParamsSchema = (JsonObject)createAssetArgs.DeepClone(),
            // Without the Plugin nothing in the Game reads the file.
            Enabled = _ => _assets.KindOf("a" + AssetSuffixes.StateTree).Length > 0 ? null : static m => m.Get(I18nKeys.AssetsRequiresStateTrees),
        });

        commands.Register(new EditorCommand(
            Id: "assets.new-cutscene",
            Title: static m => m.Get(I18nKeys.AssetsNewCutscene),
            Run: async (ctx, args) =>
            {
                var obj = args as JsonObject;
                var name = JsonNodeHelpers.TryGetString(obj?["name"], out var n) ? n : null;
                var folder = JsonNodeHelpers.TryGetString(obj?["folder"], out var f) ? f : null;
                // An Entity that has nothing to play yet plays it, and it is called as that Entity is.
                var player = ctx.Selection.Current.Active;
                var cutscene = player is null || !string.Equals(ctx.World, _options.Main.Id, StringComparison.Ordinal) ? null : (await _options.Main.CallAsync(
                    "world.get_components", new JsonObject { ["entity"] = player }))?["components"]?[CutsceneSession.Component];
                var plays = cutscene is not null && !(JsonNodeHelpers.TryGetString(cutscene["asset"], out var asset) && asset.Length > 0);
                if (plays && string.IsNullOrWhiteSpace(name) && !SelectionIds.TryParseEntityNumber(player!, out _)) name = Paths.BaseName(player!);
                var path = await CreateAuthoredAsync(ctx, "new-cutscene", AssetSuffixes.Cutscene, new CutsceneData { Duration = 5f }.ToJson(), name, folder);
                if (plays)
                {
                    await ctx.CallAsync(_options.Main.Id, "world.mutate_components", new JsonObject
                    {
                        ["entity"] = player,
                        ["components"] = new JsonObject { [CutsceneSession.Component] = new JsonObject { ["asset"] = _assets.RefOf(CutsceneData.KindId, path) } },
                    });
                }
                return new JsonObject { ["path"] = path };
            })
        {
            Icon = IconName.Keyframe,
            ParamsSchema = (JsonObject)createAssetArgs.DeepClone(),
            Enabled = _ => _assets.KindOf("a" + AssetSuffixes.Cutscene).Length > 0 ? null : static m => m.Get(I18nKeys.AssetsRequiresCutscenes),
        });

        commands.Register(new EditorCommand(
            Id: "assets.new-script",
            Title: static m => m.Get(I18nKeys.AssetsNewScript),
            Run: async (ctx, args) =>
            {
                var name = ((JsonObject)args!)["name"]!.GetValue<string>();
                if (!ScriptNameRegex().IsMatch(name))
                    throw new InvalidOperationException($"\"{name}\" is not a name of a Script.");
                var to = _dirs is { } d && !string.Equals(DirOf(_folder), d.Code, StringComparison.Ordinal) ? d.Code : _folder;
                var path = await _assets.CreateAsync(
                    Join(to, name + ScriptTemplate.Extension),
                    text: made => ScriptTemplate.Generate(_assets.Split(made).Stem));
                return new JsonObject { ["path"] = Reveal(path) };
            })
        {
            Icon = IconName.Script,
            ParamsSchema = scriptArgs,
            Ask = async ctx =>
            {
                var typed = await ctx.InputBoxAsync(new InputBoxSpec(
                    Placeholder: static m => m.Get(I18nKeys.AssetsScriptName),
                    Value: "new-script",
                    Validate: text => ScriptNameRegex().IsMatch(text)
                        ? null
                        : static m => m.Get(I18nKeys.AssetsScriptNameInvalid)));
                return typed is null ? (false, null) : (true, new JsonObject { ["name"] = typed });
            },
        });

        commands.Register(new EditorCommand(
            Id: "assets.quick-open",
            Title: static m => m.Get(I18nKeys.AssetsQuickOpen),
            Run: async (ctx, args) =>
            {
                if (args is not JsonObject obj || !JsonNodeHelpers.TryGetString(obj["path"], out var path))
                    return null;
                if (string.Equals(_assets.KindOf(path), "icicle.scene", StringComparison.Ordinal))
                {
                    await commands.RunAsync("assets.open", new JsonObject { ["path"] = path }, ctx.Source, ctx.Interactive);
                    return null;
                }
                ClearFilter();
                Go(Paths.FolderOf(path));
                Select(SelectionOps.Of([path], comparer: StringComparer.Ordinal));
                await commands.RunAsync("panel.focus.assets", null, ctx.Source, interactive: false);
                return null;
            })
        {
            Icon = IconName.Search,
            ParamsSchema = (JsonObject)pathArgs.DeepClone(),
            Ask = async ctx =>
            {
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.AssetsSearchAssets),
                    Items: _assets.AllItems()));
                return picked && value is not null ? (true, value) : (false, null);
            },
        });
    }

    private enum NavOrigin { New, Back, Forward }

    private void RegisterSort(EditorCommandRegistry commands, AssetOrder order, string id, string titleKey)
    {
        commands.Register(new EditorCommand(
            Id: id,
            Title: m => m.Get("assets", titleKey),
            Run: (_, _) =>
            {
                _sort = order;
                _mutation++;
                _file.Save();
                Invalidate();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Sort,
            Checked = _ => _sort == order,
        });
    }

    private void RegisterCopy(
        EditorCommandRegistry commands,
        JsonObject refArgs,
        string id,
        string titleKey,
        string receiptKey,
        Func<DetailedShownAsset, string, string?> fromRef)
    {
        commands.Register(new EditorCommand(
            Id: id,
            Title: m => m.Get("assets", titleKey),
            Run: (ctx, args) =>
            {
                var refStr = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["ref"], out var r) ? r : null;
                var parts = new List<string>();
                if (refStr is null)
                {
                    foreach (var p in _selection.Ids)
                    {
                        if (CopyTextOf(id, p) is { } txt) parts.Add(txt);
                    }
                }
                else
                {
                    if (fromRef(_assets.ShownDetailed(refStr), refStr) is { } txt) parts.Add(txt);
                }
                var text = string.Join('\n', parts);
                if (text.Length == 0)
                    throw new InvalidOperationException("There is nothing to copy.");
                _options.Surface()?.Copy(text);
                ctx.Status(m => m.Get("assets", receiptKey));
                return Task.FromResult<JsonNode?>(new JsonObject { ["text"] = text });
            })
        {
            Icon = IconName.Copy,
            ParamsSchema = (JsonObject)refArgs.DeepClone(),
            Enabled = ctx => ctx.Source is CommandSource.Palette or CommandSource.Key ? CopyDisabledReason(id) : null,
        });
    }

    private async Task<(bool Provided, JsonNode? Args)> AskDeleteAsync(CommandContext ctx)
    {
        var gone = _selection.Ids;
        var dryRuns = await Task.WhenAll(gone
            .Where(p => !_made.Contains(p, StringComparer.Ordinal))
            .Select(async p =>
            {
                try
                {
                    return await ctx.CallAsync(PanelCatalog.EditedApp, "asset.delete", new JsonObject
                    {
                        ["path"] = p,
                        ["dryRun"] = true,
                    }) as JsonObject;
                }
                catch (Exception ex)
                {
                    EditorAsync.ReportIfUnexpected("assets.delete_item", ex);
                    return null;
                }
            }));

        var deleted = new HashSet<string>(StringComparer.Ordinal);
        var broken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in dryRuns)
        {
            if (r is null) continue;
            foreach (var d in JsonNodeHelpers.Strings(r["deleted"])) deleted.Add(d);
            if (r["broken"] is JsonArray br)
            {
                foreach (var b in br)
                {
                    if (b is JsonObject bo && JsonNodeHelpers.TryGetString(bo["file"], out var bf))
                        broken.Add(bf);
                }
            }
            if (r["mentions"] is JsonArray mn)
            {
                foreach (var m in mn)
                {
                    if (m is JsonObject mo && JsonNodeHelpers.TryGetString(mo["file"], out var mf) &&
                        _assets.Paths.Contains(mf, StringComparer.Ordinal))
                    {
                        broken.Add(mf);
                    }
                }
            }
        }

        var left = broken.Where(f => !deleted.Contains(f)).ToList();

        string Named(MessageCatalog m, string path)
        {
            if (IsFolder(path)) return Paths.BaseName(path);
            var file = AssetId.EndsIn(path, AssetSuffixes.Import)
                ? path[..^AssetSuffixes.Import.Length]
                : path;
            if (!_assets.Paths.Contains(file, StringComparer.Ordinal))
                return m.Get(I18nKeys.AssetsManifest);
            var type = _assets.KindLookOf(_assets.KindOf(file)).Label(m);
            return m.Format(I18nKeys.AssetsNamed, ("name", _assets.NameOf(file)), ("type", type));
        }

        (string Names, string More) Listed(MessageCatalog m, IReadOnlyList<string> paths, int limit)
        {
            var head = paths.Take(limit).Select(p => Named(m, p)).ToList();
            var names = head.Count == 0
                ? string.Empty
                : head.Aggregate((first, next) => m.Format(I18nKeys.AssetsListed, ("first", first), ("next", next)));
            var extra = paths.Count - limit;
            return (names, extra > 0 ? m.Format(I18nKeys.AssetsMore, ("n", extra)) : string.Empty);
        }

        var (picked, ok) = await ctx.QuickPickAsync(new QuickPickSpec<bool>(
            Placeholder: m =>
            {
                var (names, more) = Listed(m, gone, 3);
                return m.Format(I18nKeys.AssetsDeleteTitle, ("names", names), ("more", more));
            },
            Items:
            [
                new QuickPickItem<bool>(
                    Id: "delete",
                    Value: true,
                    Label: static m => m.Get(I18nKeys.CommonDelete),
                    Keys: left.Count > 0
                        ? m =>
                        {
                            var (names, more) = Listed(m, left, 2);
                            return m.Format(I18nKeys.AssetsBreaks, ("names", names), ("more", more));
                        }
                        : null,
                    Tooltip: static m => m.Get(I18nKeys.AssetsDeleteBody)),
                new QuickPickItem<bool>("cancel", false, static m => m.Get(I18nKeys.CommonCancel)),
            ]));
        return picked && ok ? (true, new JsonObject()) : (false, null);
    }

    private async Task<List<(string From, string To)>> RelocateAsync(
        CommandContext ctx,
        IReadOnlyList<string> chosen,
        Func<string, string> destination)
    {
        async Task MoveAsync(string from, string to)
        {
            bool Under(string p) => string.Equals(p, from, StringComparison.Ordinal) ||
                                    p.StartsWith(from + "/", StringComparison.Ordinal);
            if (_assets.Paths.Any(Under))
            {
                await ctx.CallAsync(PanelCatalog.EditedApp, "asset.move", new JsonObject
                {
                    ["from"] = from,
                    ["to"] = to,
                });
            }
            _made = _made.Select(f => Under(f) ? to + f[from.Length..] : f).ToList();
            _mutation++;
            await _assets.RelistAsync();
        }

        var moves = new List<(string From, string To)>(chosen.Count);
        foreach (var from in chosen)
        {
            var to = destination(from);
            await MoveAsync(from, to);
            moves.Add((from, to));
            ctx.Group.Record(UndoWrite.FromAction(new DelegateUndoAction(
                undo: () => MoveAsync(to, from),
                redo: () => MoveAsync(from, to))));
        }

        string Swap(string id)
        {
            foreach (var (f, dest) in moves)
            {
                if (string.Equals(f, id, StringComparison.Ordinal)) return dest;
            }
            return id;
        }

        Select(SelectionOps.WithRenamed(_selection, Swap, StringComparer.Ordinal));
        return moves;
    }

    /// <summary>Shows the folder of a new file and selects it.</summary>
    private string Reveal(string path)
    {
        Go(Paths.FolderOf(path));
        Select(SelectionOps.Of([path], comparer: StringComparer.Ordinal));
        return path;
    }

    private IReadOnlyList<AssetEntry> Entries(MessageCatalog? messages = null)
    {
        var msg = messages ?? _options.Messages();
        var paths = _assets.Paths;
        if (_cachedEntries is not null &&
            ReferenceEquals(_cachedPaths, paths) &&
            string.Equals(_cachedLocale, msg.Locale, StringComparison.Ordinal) &&
            string.Equals(_cachedFolder, _folder, StringComparison.Ordinal) &&
            string.Equals(_cachedFilter, _filter.Text, StringComparison.Ordinal) &&
            _cachedMutation == _mutation)
        {
            return _cachedEntries;
        }

        var made = new List<string>(_made.Count + 2);
        made.AddRange(_made);
        if (_dirs is { } d) { made.Add(d.Assets); made.Add(d.Code); }
        _cachedEntries = AssetEntries.In(_assets, msg, _folder, new AssetEntriesOptions(
            Text: _filter.Text,
            Types: _types,
            By: _sort,
            Made: made));
        _cachedPaths = paths;
        _cachedLocale = msg.Locale;
        _cachedFolder = _folder;
        _cachedFilter = _filter.Text;
        _cachedMutation = _mutation;
        return _cachedEntries;
    }

    private bool IsFiltering() => !string.IsNullOrWhiteSpace(_filter.Text) || _types.Count > 0;

    private void ClearFilter()
    {
        _filter.Text = string.Empty;
        _types = new HashSet<string>(StringComparer.Ordinal);
        _mutation++;
    }

    private string EditNameOf(string path) =>
        Paths.BaseName(IsFolder(path) ? path : _assets.Split(path).Stem);

    private string SpokenName(MessageCatalog m, AssetEntry e) =>
        e.Folder ? e.Name : m.Format(I18nKeys.AssetsTyped, ("name", e.Name), ("type", _assets.KindLookOf(e.Kind).Label(m)));

    private bool IsFolder(string path) =>
        path.Length == 0 ||
        _made.Contains(path, StringComparer.Ordinal) ||
        IsFixed(path) ||
        _assets.Paths.Any(p => p.StartsWith(path + "/", StringComparison.Ordinal));

    private bool IsFixed(string path) =>
        _dirs is { } d &&
        ((d.Assets + "/").StartsWith(path + "/", StringComparison.Ordinal) ||
         (d.Code + "/").StartsWith(path + "/", StringComparison.Ordinal));

    private string? DirOf(string path)
    {
        if (_dirs is not { } d) return null;
        var withSlash = path + "/";
        if (withSlash.StartsWith(d.Assets + "/", StringComparison.Ordinal)) return d.Assets;
        if (withSlash.StartsWith(d.Code + "/", StringComparison.Ordinal)) return d.Code;
        return null;
    }

    private bool IsMovable(string from, string to) =>
        _dirs is null || (!IsFixed(from) && DirOf(to) is { } td && string.Equals(td, DirOf(from), StringComparison.Ordinal));

    private string Home() =>
        _dirs is { } d && DirOf(_folder) is null ? d.Assets : _folder;

    private bool IsTaken(string path) =>
        _assets.Paths.Contains(path, StringComparer.Ordinal) || IsFolder(path);

    private string FreePath(string path) => _assets.NamesLike(path).First(p => !IsTaken(p));

    private static string Join(string dir, string name) => dir.Length == 0 ? name : $"{dir}/{name}";

    private bool Can(string method) => _options.Can?.Invoke(method) ?? false;

    private void Select(Selection<string> next)
    {
        _selection = next;
        _options.Changed?.Invoke(next);
        Invalidate();
    }

    private void Go(string to, NavOrigin origin = NavOrigin.New)
    {
        if (string.Equals(to, _folder, StringComparison.Ordinal)) return;
        var s = _options.Surface();
        var items = s?.Tree.FindKey(ItemsKey);
        var focused = s?.State.FocusedId;
        var held = items is not null &&
                   (string.Equals(focused, items.Id, StringComparison.Ordinal) ||
                    (focused is not null && focused.StartsWith(items.Id + "/", StringComparison.Ordinal)));
        var left = _folder;
        if (origin == NavOrigin.Back) _forward.Add(_folder);
        else _back.Add(_folder);
        if (origin == NavOrigin.New) _forward.Clear();
        _folder = to;
        _mutation++;
        _file.Save();
        Invalidate();
        if (!held || items is null) return;
        s!.Focus(items.Id, s.State.Modality);
        var shown = Entries();
        var next = shown.FirstOrDefault(e => (left + "/").StartsWith(e.Path + "/", StringComparison.Ordinal)) ??
                   (shown.Count > 0 ? shown[0] : null);
        if (next is not null) _list.Focus(next.Path);
    }

    private void StartRename(string path)
    {
        Go(Paths.FolderOf(path));
        if (!Entries().Any(e => string.Equals(e.Path, path, StringComparison.Ordinal)))
            ClearFilter();
        _list.StartRename(path);
    }

    private UiDragPayload BuildDragPayload(IReadOnlyList<AssetEntry> chosen)
    {
        var paths = new string[chosen.Count];
        var kinds = new string[chosen.Count];
        for (var i = 0; i < chosen.Count; i++)
        {
            var e = chosen[i];
            if (e.Folder)
            {
                paths[i] = e.Path;
                kinds[i] = e.Kind;
            }
            else
            {
                var summary = _assets.AssetOf(e.Path);
                paths[i] = summary?.Path ?? e.Path;
                kinds[i] = summary?.Kind ?? e.Kind;
            }
        }
        return DragPayloads.Assets(paths, kinds, chosen.Count > 0 ? chosen[0].Name : string.Empty);
    }

    private string? CopyTextOf(string commandId, string path) => commandId switch
    {
        "assets.copy-id" => IsFolder(path) ? null : _assets.IdOf(path),
        "assets.copy-reference" => IsFolder(path)
            ? null
            : _assets.AssetOf(path) is { } a ? _assets.RefOf(a.Kind, a.Path) : null,
        "assets.copy-path" => path,
        _ => null,
    };

    private Func<MessageCatalog, string>? CopyDisabledReason(string commandId)
    {
        if (_selection.IsEmpty) return static m => m.Get(I18nKeys.AssetsRequiresAsset);
        if (_selection.Ids.All(p => CopyTextOf(commandId, p) is not null)) return null;
        return commandId == "assets.copy-id"
            ? static m => m.Get(I18nKeys.AssetsRequiresId)
            : static m => m.Get(I18nKeys.AssetsRequiresType);
    }

    private IReadOnlyList<MenuEntry> BuildContextMenu(string? path)
    {
        MenuEntry[] make =
        [
            new MenuCommand("assets.new-folder"),
            new MenuSubmenu("new", static m => m.Get(I18nKeys.AssetsNewMenu),
            [
                new MenuCommand("assets.new-material"),
                new MenuCommand("assets.new-scene"),
                new MenuCommand("assets.new-state-tree"),
                new MenuCommand("assets.new-cutscene"),
                new MenuCommand("assets.new-script"),
            ]),
        ];

        if (path is null)
        {
            return
            [
                new MenuCommand("assets.import"),
                .. make,
                MenuEntry.Separator,
                new MenuSubmenu("sort", static m => m.Get(I18nKeys.AssetsSortBy),
                [
                    new MenuCommand("assets.sort-name"),
                    new MenuCommand("assets.sort-type"),
                ]),
                MenuEntry.Separator,
                new MenuCommand("assets.reveal"),
            ];
        }

        var entries = new List<MenuEntry>
        {
            new MenuCommand("assets.open", new JsonObject { ["path"] = path }),
        };
        var placed = IsFolder(path) ? null : _assets.AssetOf(path);
        if (placed is not null && DropRecipes.IsPlaceable(placed.Kind))
            entries.Add(new MenuCommand("assets.place", new JsonObject { ["path"] = placed.Path }));
        entries.Add(new MenuCommand("assets.reveal", new JsonObject { ["path"] = path }));
        entries.Add(MenuEntry.Separator);
        entries.Add(new MenuCommand("assets.rename"));
        entries.Add(new MenuCommand("assets.duplicate"));
        entries.Add(new MenuCommand("assets.delete"));
        entries.Add(MenuEntry.Separator);
        entries.Add(new MenuCommand("assets.copy-id", DisabledReason: CopyDisabledReason("assets.copy-id")));
        entries.Add(new MenuCommand("assets.copy-reference", DisabledReason: CopyDisabledReason("assets.copy-reference")));
        entries.Add(new MenuCommand("assets.copy-path", DisabledReason: CopyDisabledReason("assets.copy-path")));
        entries.Add(MenuEntry.Separator);
        entries.AddRange(make);
        return entries;
    }

    private UiDrop BuildFolderDrop(string to) => new(
        Accept: (payload, _) =>
        {
            if (DragPayloads.FilesOf(payload) is not null)
                return _options.ImportFiles is not null && (_dirs is null || DirOf(to) is not null) ? UiDropEffect.Copy : null;
            var dragged = DragPayloads.AssetsOf(payload);
            if (dragged is null) return null;
            var moving = FilesIn(dragged.Paths);
            if (moving.Any(p => string.Equals(to, p, StringComparison.Ordinal) ||
                                to.StartsWith(p + "/", StringComparison.Ordinal) ||
                                !IsMovable(p, to)))
            {
                return null;
            }
            return moving.Any(p => !string.Equals(Paths.FolderOf(p), to, StringComparison.Ordinal))
                ? UiDropEffect.Move
                : null;
        },
        OnDrop: (payload, _, _) =>
        {
            if (DragPayloads.FilesOf(payload) is { } files)
            {
                if (_options.ImportFiles is not null)
                    EditorAsync.Track(_options.ImportFiles(files.Paths, to), "assets.import");
                return;
            }
            var dragged = DragPayloads.AssetsOf(payload);
            if (dragged is null) return;
            var paths = FilesIn(dragged.Paths)
                .Where(p => !string.Equals(Paths.FolderOf(p), to, StringComparison.Ordinal))
                .ToList();
            RunButton("assets.move", new JsonObject
            {
                ["paths"] = JsonUtil.StringArray(paths),
                ["folder"] = to,
            });
        });

    private bool IsDropTarget(string path)
    {
        var s = _options.Surface();
        var tid = s?.State.Drag?.TargetId;
        return tid is not null && string.Equals(s!.Tree.FindLayout(tid)?.Node.Key, $"asset:{path}", StringComparison.Ordinal);
    }

    private UiNode WrapItem(BuildContext ctx, AssetEntry e, UiNode node)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var target = e.Folder && IsDropTarget(e.Path);
        var background = target ? t.Color.Accent.Muted : _list.Background(t, e.Path);

        UiTooltip? tooltip = null;
        if (!e.Folder)
        {
            var data = new List<string>(2) { e.Path };
            if (_assets.IdOf(e.Path) is { } id) data.Add(id);
            tooltip = new UiTooltip(e.Name, Description: _assets.KindLookOf(e.Kind).Label(msg), Data: data);
        }

        return _list.Row(e.Path, node with
        {
            Key = $"asset:{e.Path}",
            Name = SpokenName(msg, e),
            Tooltip = tooltip,
            Style = (node.Style ?? UiStyle.Empty) with
            {
                Radius = t.Radius.Sm,
                Background = background,
                Border = target ? new UiBorder(t.Stroke.Hairline, t.Color.Accent.Base) : null,
            },
            Variants = EditorControls.RowHover(t, background),
            Drop = e.Folder ? BuildFolderDrop(e.Path) : null,
            Drag = new UiDrag(() =>
            {
                var shown = Entries();
                if (_selection.Contains(e.Path, StringComparer.Ordinal))
                    return BuildDragPayload(shown.Where(s => _selection.Contains(s.Path, StringComparer.Ordinal)).ToList());
                Select(SelectionOps.Of([e.Path], comparer: StringComparer.Ordinal));
                return BuildDragPayload([e]);
            }),
        });
    }

    private UiText TypeCaption(BuildContext ctx, AssetEntry e, TextAlign align = TextAlign.Start)
    {
        var look = _assets.KindLookOf(e.Kind);
        return new UiText(
            look.Label(ctx.Messages),
            EditorControls.TextStyleOf(ctx.Tokens.Type.Caption),
            Verbatim: look.Own,
            MaxLines: 1,
            Align: align);
    }

    private UiNode BuildTile(BuildContext ctx, AssetEntry e)
    {
        var t = ctx.Tokens;
        var type = e.Folder ? null : _assets.KindLookOf(e.Kind);
        var image = e.Folder ? null : _thumbnails.Get(e.Kind, e.Path);
        var selected = _selection.Contains(e.Path, StringComparer.Ordinal);

        var thumbKids = new List<UiNode>(3)
        {
            image is not null
                ? new UiNode
                {
                    Key = "image",
                    Image = new UiImage(image.ToImageSource(), Fit: UiImageFit.Contain),
                    Style = new UiStyle { Width = _thumb - 8.0, Height = _thumb - 8.0 },
                }
                : EditorControls.IconNode("icon", type?.Icon ?? IconName.Folder, t.Size.IconXl),
        };
        if (type is not null && image is not null)
        {
            thumbKids.Add(new UiNode
            {
                Key = "badge",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0.0,
                    Bottom = 0.0,
                    Width = BadgeSize,
                    Height = BadgeSize + Stripe,
                    Padding = new Edges(0.0, 0.0, Stripe, 0.0),
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Radius = new Radii(0.0, t.Radius.Sm, 0.0, 0.0),
                    Background = t.Color.Surface.Raised,
                    Color = t.Color.Text.Secondary,
                },
                Children = [EditorControls.IconNode("icon", type.Icon, t.Size.IconSm)],
            });
        }
        if (type is not null)
        {
            thumbKids.Add(new UiNode
            {
                Key = "stripe",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0.0,
                    Bottom = 0.0,
                    Width = _thumb,
                    Height = Stripe,
                    Background = AssetLooks.ColorOf(type.Hue, t),
                },
            });
        }

        var labelKids = new List<UiNode>(2)
        {
            _list.RenameBox(ctx, e.Path, caption: true, new UiStyle { Width = DimensionValue.Percent(100) }) ?? new UiNode
            {
                Key = "name",
                Style = new UiStyle { Color = selected ? t.Color.Text.Primary : t.Color.Text.Secondary },
                Text = new UiText(
                    e.Name,
                    EditorControls.TextStyleOf(t.Type.Caption),
                    Verbatim: true,
                    MaxLines: 1,
                    Overflow: TextOverflow.EllipsisMiddle,
                    Align: TextAlign.Center),
            },
        };
        if (type is not null)
        {
            labelKids.Add(new UiNode
            {
                Key = "type",
                Style = new UiStyle { Color = t.Color.Text.Tertiary },
                Text = TypeCaption(ctx, e, TextAlign.Center),
            });
        }

        return WrapItem(ctx, e, new UiNode
        {
            Role = UiRole.GridCell,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                AlignItems = AlignItems.Center,
                Gap = 4.0,
                Padding = new Edges(4.0, 0.0, 2.0, 0.0),
            },
            Children =
            [
                new UiNode
                {
                    Key = "thumb",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Relative,
                        Width = _thumb,
                        Height = _thumb,
                        FlexShrink = 0.0,
                        AlignItems = AlignItems.Center,
                        JustifyContent = JustifyContent.Center,
                        Radius = t.Radius.Sm,
                        Overflow = OverflowMode.Clip,
                        Background = t.Color.Surface.Raised,
                        Color = t.Color.Text.Tertiary,
                    },
                    Children = thumbKids,
                },
                new UiNode
                {
                    Key = "label",
                    Style = new UiStyle
                    {
                        Width = DimensionValue.Percent(100),
                        FlexDirection = FlexDirection.Column,
                        Padding = Edges.Symmetric(0.0, 2.0),
                    },
                    Children = labelKids,
                },
            ],
        });
    }

    private UiNode BuildRow(BuildContext ctx, AssetEntry e)
    {
        var t = ctx.Tokens;
        var type = e.Folder ? null : _assets.KindLookOf(e.Kind);
        var selected = _selection.Contains(e.Path, StringComparer.Ordinal);
        var kids = new List<UiNode>(4);
        if (type is not null)
        {
            kids.Add(new UiNode
            {
                Key = "stripe",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0.0,
                    Top = 3.0,
                    Bottom = 3.0,
                    Width = Stripe,
                    Radius = t.Radius.Xs,
                    Background = AssetLooks.ColorOf(type.Hue, t),
                },
            });
        }
        kids.Add(EditorControls.IconNode("icon", type?.Icon ?? IconName.Folder, t.Size.Icon, new UiStyle
        {
            FlexShrink = 0.0,
            Color = selected ? t.Color.Text.Primary : t.Color.Text.Secondary,
        }));
        kids.Add(_list.RenameBox(ctx, e.Path, caption: false, new UiStyle { FlexGrow = 1.0 }) ?? new UiNode
        {
            Key = "name",
            Style = new UiStyle { FlexGrow = 1.0, FlexShrink = 1.0, MinWidth = 0.0, Color = t.Color.Text.Primary },
            Text = new UiText(
                e.Name,
                EditorControls.TextStyleOf(t.Type.Body),
                Verbatim: true,
                MaxLines: 1,
                Overflow: TextOverflow.EllipsisMiddle),
        });
        if (type is not null)
        {
            kids.Add(new UiNode
            {
                Key = "type",
                Style = new UiStyle { Width = TypeColumnWidth, FlexShrink = 0.0, Color = t.Color.Text.Secondary },
                Text = TypeCaption(ctx, e),
            });
        }

        return WrapItem(ctx, e, new UiNode
        {
            Role = UiRole.ListItem,
            Style = new UiStyle
            {
                Position = PositionMode.Relative,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 8.0,
                Padding = new Edges(0.0, 8.0, 0.0, 10.0),
            },
            Children = kids,
        });
    }

    private UiNode BuildListHeader(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;

        UiNode Column(AssetOrder order, string id, string label, UiStyle extra)
        {
            var active = _sort == order;
            var tip = ctx.CommandTooltip(id);
            var kids = new List<UiNode>(2)
            {
                new() { Key = "label", Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Caption), MaxLines: 1) },
            };
            if (active) kids.Add(EditorControls.IconNode("order", IconName.ChevronDown, t.Size.IconXs));
            return new UiNode
            {
                Key = order == AssetOrder.Name ? "by-name" : "by-type",
                Role = UiRole.Button,
                Name = tip.Title,
                States = new UiStates { Checked = active ? UiCheckedState.Checked : UiCheckedState.Unchecked },
                Tooltip = tip,
                Style = EditorControls.MergeStyle(new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 4.0,
                    MinWidth = 0.0,
                    Color = active ? t.Color.Text.Secondary : t.Color.Text.Tertiary,
                }, extra),
                Variants = new UiVariants { Hover = new UiPaintStyle { Color = t.Color.Text.Primary } },
                Children = kids,
                OnClick = _ => RunButton(id),
            };
        }

        return new UiNode
        {
            Key = "assets-header",
            Style = new UiStyle
            {
                Height = t.Size.Row,
                FlexShrink = 0.0,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 8.0,
                Padding = new Edges(0.0, 8.0, 0.0, 10.0),
            },
            Children =
            [
                Column(AssetOrder.Name, "assets.sort-name", msg.Get(I18nKeys.AssetsName),
                    new UiStyle { FlexGrow = 1.0, FlexShrink = 1.0, FlexBasis = 0.0 }),
                Column(AssetOrder.Type, "assets.sort-type", msg.Get(I18nKeys.AssetsType),
                    new UiStyle { Width = TypeColumnWidth, FlexShrink = 0.0 }),
            ],
        };
    }

    private UiNode? BuildTypeChips(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var present = AssetEntries.TypesIn(_assets, msg, _folder);
        var kinds = new List<string>(present.Count + _types.Count);
        kinds.AddRange(present);
        foreach (var k in _types)
        {
            if (!present.Contains(k, StringComparer.Ordinal)) kinds.Add(k);
        }
        if (kinds.Count < 2 && _types.Count == 0) return null;

        var chips = new UiNode[kinds.Count];
        for (var i = 0; i < kinds.Count; i++)
        {
            var kind = kinds[i];
            var look = _assets.KindLookOf(kind);
            var on = _types.Contains(kind);
            var label = look.Label(msg);
            chips[i] = new UiNode
            {
                Key = $"type-{kind}",
                Role = UiRole.Button,
                Name = label,
                States = new UiStates { Checked = on ? UiCheckedState.Checked : UiCheckedState.Unchecked },
                Style = new UiStyle
                {
                    Height = t.Size.ControlSm,
                    FlexShrink = 0.0,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 4.0,
                    Padding = new Edges(0.0, 8.0, 0.0, 6.0),
                    Radius = t.Radius.Full,
                    Border = new UiBorder(t.Stroke.Hairline, on ? t.Color.Accent.Base : t.Color.Border.Default),
                    Background = on ? t.Color.Accent.Muted : null,
                    Color = on ? t.Color.Text.Primary : t.Color.Text.Secondary,
                },
                Variants = EditorControls.RowHover(t, on ? t.Color.Accent.Muted : null),
                Children =
                [
                    EditorControls.IconNode("icon", look.Icon, t.Size.IconXs),
                    new UiNode
                    {
                        Key = "label",
                        Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: look.Own),
                    },
                ],
                OnClick = _ =>
                {
                    var next = new HashSet<string>(_types, StringComparer.Ordinal);
                    if (!next.Remove(kind)) next.Add(kind);
                    _types = next;
                    _mutation++;
                    Invalidate();
                },
            };
        }

        return new UiNode
        {
            Key = "types",
            Role = UiRole.Group,
            Name = msg.Get(I18nKeys.AssetsTypes),
            Style = new UiStyle
            {
                MaxWidth = DimensionValue.Percent(100),
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                FlexWrap = FlexWrap.Wrap,
                Gap = 4.0,
            },
            Children = chips,
        };
    }

    private UiNode BuildBreadcrumb(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var parts = _folder.Length == 0 ? [] : _folder.Split('/');
        var projectName = _options.ProjectName?.Invoke();

        UiNode Crumb(string key, string label, string to, bool last) => new()
        {
            Key = key,
            Role = UiRole.Button,
            Name = label,
            Style = new UiStyle
            {
                FlexShrink = last ? 1.0 : 0.0,
                MinWidth = 0.0,
                Padding = Edges.Symmetric(0.0, 2.0),
                Radius = t.Radius.Sm,
                Color = last ? t.Color.Text.Primary : t.Color.Text.Secondary,
            },
            Variants = new UiVariants { Hover = new UiPaintStyle { Color = t.Color.Text.Primary } },
            Children =
            [
                new UiNode
                {
                    Key = "label",
                    Text = new UiText(
                        label,
                        EditorControls.TextStyleOf(t.Type.Body),
                        Verbatim: key != "root" || projectName is not null,
                        MaxLines: 1),
                },
            ],
            OnClick = _ => Go(to),
        };

        var kids = new List<UiNode>(2 + parts.Length * 2)
        {
            EditorControls.IconNode("icon", IconName.Folder, t.Size.Icon, new UiStyle
            {
                FlexShrink = 0.0,
                Margin = new Edges(0.0, 4.0, 0.0, 0.0),
                Color = t.Color.Text.Tertiary,
            }),
            Crumb("root", projectName ?? msg.Get(I18nKeys.PanelsAssets), string.Empty, parts.Length == 0),
        };
        for (var i = 0; i < parts.Length; i++)
        {
            kids.Add(EditorControls.IconNode(
                string.Create(CultureInfo.InvariantCulture, $"chevron-{i}"),
                IconName.ChevronRight,
                t.Size.IconSm,
                new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Tertiary }));
            kids.Add(Crumb(
                string.Create(CultureInfo.InvariantCulture, $"crumb-{i}"),
                parts[i],
                string.Join('/', parts[..(i + 1)]),
                i == parts.Length - 1));
        }

        return new UiNode
        {
            Key = "breadcrumb",
            Role = UiRole.Group,
            Name = msg.Get(I18nKeys.PanelsAssets),
            Style = new UiStyle
            {
                FlexShrink = 1.0,
                MinWidth = 0.0,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 2.0,
            },
            Children = kids,
        };
    }

    private UiNode BuildToolbar(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var kids = new List<UiNode>(4)
        {
            BuildBreadcrumb(ctx),
            new() { Key = "space", Style = new UiStyle { FlexGrow = 1.0 } },
            _filter.Node(ctx, new UiStyle { Width = 200.0, FlexGrow = 0.0 }),
        };
        if (BuildTypeChips(ctx) is { } chips) kids.Add(chips);
        return new UiNode
        {
            Key = "assets-toolbar",
            Style = new UiStyle
            {
                MinHeight = t.Size.Toolbar,
                FlexShrink = 0.0,
                FlexDirection = FlexDirection.Row,
                FlexWrap = FlexWrap.Wrap,
                AlignItems = AlignItems.Center,
                Gap = 8.0,
                Padding = new Edges(4.0, 8.0, 4.0, 12.0),
            },
            Children = kids,
        };
    }

    private void RunButton(string id, JsonNode? args = null) =>
        EditorAsync.Track(_registry?.RunAsync(id, args, CommandSource.Button, interactive: true), $"cmd:{id}");

    private void Invalidate()
    {
        _version++;
        _options.Rebuild();
    }

    private static List<string> FilesIn(IEnumerable<string> paths)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var p in paths)
        {
            var f = Paths.FileOf(p);
            if (seen.Add(f)) list.Add(f);
        }
        return list;
    }
}
