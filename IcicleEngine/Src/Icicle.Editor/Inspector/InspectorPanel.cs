using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Timeline;
using Icicle.Editor.Undo;
using Icicle.Gpu;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Inspector;

/// <summary>Configuration options for <see cref="InspectorPanel"/>.</summary>
public sealed record InspectorPanelOptions(
    AppSession Main,
    AssetCatalogue Assets,
    Func<AppSession> World,
    Func<Selection<string>> Selection,
    Func<string?> Asset,
    EditorFields Fields,
    IMenuController Menus,
    Func<UiSurface?> Surface,
    Action Rebuild,
    Func<double> Now,
    IUserPreferenceStore? Preferences = null,
    Func<MessageCatalog, string?>? SceneName = null,
    Func<string, IGpuTexture?>? ThumbnailTexture = null,
    GroundFiles? Ground = null,
    CutsceneSession? Cutscenes = null);

/// <summary>
/// Dynamic schema-driven Inspector panel for single/multi-entity component editing, Scene resources,
/// authored <c>.material</c> files (shading model switch + params + debounced preview sphere),
/// <c>.png</c> texture dimension/preview display, lock-to-target, and all 10 <c>inspector.*</c> commands.
/// </summary>
public sealed partial class InspectorPanel : IEditorPanel
{
    private const string AppPlugin = "icicle.app";
    private const string VisibilityComponent = "icicle.Visibility";
    private const string MeshRendererComponent = "icicle.MeshRenderer";
    private const string SceneInstanceComponent = "icicle.SceneInstance";
    private const string SubSceneComponent = "icicle.SubScene";
    private const string SceneOverridesComponent = "icicle.SceneOverrides";
    private const string SoundKind = "icicle.audio";

    private static readonly FrozenSet<string> HiddenComponents =
        new[] { "icicle.SceneId", "icicle.ChildOf", VisibilityComponent }.ToFrozenSet(StringComparer.Ordinal);

    private enum OwnerKind { Component, Resource, Material, StateTree, Cutscene, Plants }

    private sealed record FieldOwner(OwnerKind Kind, string Id, IReadOnlyList<string> Entities, string? SchemaId = null)
    {
        public string SchemaOwnerId => SchemaId ?? Id;
    }

    private sealed record BoundField(string Key, string Label, SchemaField Field, FieldOwner Owner, string[] Path, JsonNode? Default);

    private sealed record LockTarget(Selection<string>? Entities, string? Asset);

    private sealed record CopiedComponent(string Component, string Text);

    private sealed record InstanceOverrideInfo(
        string InstanceId,
        bool HasOverrides,
        Dictionary<string, HashSet<string>> ComponentsByRelPath,
        ImmutableArray<string> StaleTargets);

    private sealed class DelegateFieldTarget<T, TStart, TNext>(
        string key,
        UndoLabel label,
        UndoStack undo,
        Func<TStart> start,
        Func<TStart, Func<T, T>, TNext> next,
        Func<TNext, IUndoRecorder, Task> preview,
        Func<TNext, IUndoRecorder, Task> write,
        Func<Task> revert) : IFieldTarget<T, TStart, TNext>
    {
        public string Key => key;
        public UndoLabel Label => label;
        public UndoStack Undo => undo;
        public TStart Start() => start();
        public TNext Next(TStart from, Func<T, T> apply) => next(from, apply);
        public Task PreviewAsync(TNext value, IUndoRecorder group) => preview(value, group);
        public Task WriteAsync(TNext value, IUndoRecorder group) => write(value, group);
        public Task RevertAsync() => revert();
    }

    internal const int MaxEulerCacheEntries = 512;

    private readonly record struct QuatCacheKey(int X, int Y, int Z, int W)
    {
        public static QuatCacheKey From(double[] q) => new(
            NormalizeFloatBits((float)q[0]),
            NormalizeFloatBits((float)q[1]),
            NormalizeFloatBits((float)q[2]),
            NormalizeFloatBits((float)q[3]));

        private static int NormalizeFloatBits(float f) =>
            f == 0f ? 0 : BitConverter.SingleToInt32Bits(f);
    }

    // Bounded LRU of typed Euler triples per 32-bit quaternion key so pole-adjacent values round-trip cleanly.
    private static readonly Lock EulerCacheGate = new();
    private static readonly Dictionary<QuatCacheKey, LinkedListNode<(QuatCacheKey Key, double[] Euler)>> EulerCache = new(MaxEulerCacheEntries);
    private static readonly LinkedList<(QuatCacheKey Key, double[] Euler)> EulerLru = new();

    internal static int EulerCacheCount
    {
        get { lock (EulerCacheGate) return EulerCache.Count; }
    }

    internal static void ClearEulerCache()
    {
        lock (EulerCacheGate)
        {
            EulerCache.Clear();
            EulerLru.Clear();
        }
    }

    internal static bool TryGetCachedEuler(double[] q, out double[] euler)
    {
        var key = QuatCacheKey.From(q);
        lock (EulerCacheGate)
        {
            if (EulerCache.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(node, EulerLru.First))
                {
                    EulerLru.Remove(node);
                    EulerLru.AddFirst(node);
                }
                euler = node.Value.Euler;
                return true;
            }
        }
        euler = [];
        return false;
    }

    internal static void SetCachedEuler(double[] q, double[] euler)
    {
        var key = QuatCacheKey.From(q);
        var copy = new[] { euler[0], euler[1], euler[2] };
        lock (EulerCacheGate)
        {
            if (EulerCache.TryGetValue(key, out var existing))
            {
                existing.Value = (key, copy);
                if (!ReferenceEquals(existing, EulerLru.First))
                {
                    EulerLru.Remove(existing);
                    EulerLru.AddFirst(existing);
                }
                return;
            }
            if (EulerCache.Count >= MaxEulerCacheEntries && EulerLru.Last is { } oldest)
            {
                EulerLru.RemoveLast();
                EulerCache.Remove(oldest.Value.Key);
                oldest.Value = (key, copy);
                EulerLru.AddFirst(oldest);
                EulerCache[key] = oldest;
                return;
            }
            var node = EulerLru.AddFirst((key, copy));
            EulerCache[key] = node;
        }
    }

    private readonly InspectorPanelOptions _options;
    private readonly MaterialFiles _materials;
    private readonly AssetThumbnails _thumbnails;
    // The size of the shown Texture, read again with each new picture of it.
    /// <summary>What the App knows of a file, by the path or the picture of it.</summary>
    private (object? Of, JsonNode? Details) _facts;
    private readonly SoundPreview _sound;
    private readonly FieldGestures _gestures;
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _openGroups = new(StringComparer.Ordinal);

    private EditorCommandRegistry? _registry;
    private JsonObject? _cachedSchemaSource;
    private Dictionary<string, JsonObject>? _componentSchemas;
    private Dictionary<string, JsonObject>? _resourceSchemas;
    private LockTarget? _locked;
    private LockTarget? _mainLock;
    private AppSession? _inspectedApp;
    private Dictionary<string, Dictionary<string, JsonNode?>> _data = new(StringComparer.Ordinal);
    private Dictionary<string, InstanceOverrideInfo> _overrides = new(StringComparer.Ordinal);
    private Dictionary<string, JsonNode?> _resources = new(StringComparer.Ordinal);
    private Dictionary<string, (BoundField Bound, FieldShape Shape)> _shownFields = new(StringComparer.Ordinal);
    private ImmutableArray<string> _shownIds;
    private bool _stale = true;
    private bool _reading;
    private int _writes;
    private bool _scaleLock;
    private double _keyBurst = KeyBurstTracker.DefaultWindowMs;
    private CopiedComponent? _copied;
    // The name an Entity is being given, shown until the App has renamed it or refused.
    private (string From, string To)? _renaming;
    private string? _addFromNodeId;
    private EntityIndex? _seenIndex;
    private int _version;
    private (string? Asset, Selection<string>? Selection, bool Locked) _frameTarget;

    public int Version => _version + (_options.Cutscenes?.Version ?? 0);
    public bool IsLocked => _locked is not null;

    public InspectorPanel(InspectorPanelOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Fields.LabelWidthChosen = () =>
        {
            if (_options.Preferences is { } prefs)
                EditorAsync.Track(prefs.WriteSettingAsync("inspector", "labelWidth", _options.Fields.LabelWidth is { } width ? JsonValue.Create(Math.Round(width)) : null), "inspector.save_label_width");
        };
        _gestures = new FieldGestures(options.Now, t => Context()?.Toast(t), () => _keyBurst);
        _materials = new MaterialFiles(new MaterialFilesOptions(
            Main: options.Main,
            NameOf: options.Assets.NameOf,
            Toast: toast => Context()?.Toast(toast),
            Rebuild: Invalidate,
            Now: options.Now));
        _logic = LogicEditor.Documents(options.Main, toast => Context()?.Toast(toast), Invalidate);
        _stateTrees = StateTreeEditor.Documents(options.Main, toast => Context()?.Toast(toast), Invalidate);
        _ground = options.Ground ?? new GroundFiles(options.Main, toast => Context()?.Toast(toast), Invalidate);
        _tileMaps = TileBrush.Documents(options.Main, toast => Context()?.Toast(toast), Invalidate);
        options.Assets.OnChanged(paths =>
        {
            _tileMaps.Changed(paths);
            _ground.Changed(paths);
            _logic.Changed(paths);
            _stateTrees.Changed(paths);
            _materials.Changed(paths);
            _facts = default;
            Invalidate();
        });
        _sound = new SoundPreview(options.Main, Invalidate);
        _thumbnails = new AssetThumbnails(options.Main, options.Assets, Invalidate, sharedTexture: options.ThumbnailTexture);
    }

    public Task CancelGesturesAsync()
    {
        _options.Fields.EndChoice();
        return _gestures.CancelAsync();
    }

    public void MarkStale() => _stale = true;

    public void Replaced(AppSession app)
    {
        if (ReferenceEquals(app, _options.World()))
        {
            _locked = LockElsewhere(_locked);
            Invalidate();
        }
        else if (ReferenceEquals(app, _options.Main))
        {
            _mainLock = LockElsewhere(_mainLock);
        }
    }

    public void Renamed(AppSession app, Func<Selection<string>, Selection<string>> follow)
    {
        ArgumentNullException.ThrowIfNull(follow);
        if (!ReferenceEquals(app, _options.World()))
        {
            if (ReferenceEquals(app, _options.Main) && _mainLock?.Entities is { } ml)
                _mainLock = new LockTarget(follow(ml), null);
            return;
        }
        var current = Target();
        var updated = follow(current);
        for (var i = 0; i < current.Ids.Length && i < updated.Ids.Length; i++)
        {
            if (_data.TryGetValue(current.Ids[i], out var comps))
                _data[updated.Ids[i]] = comps;
        }
        if (_locked?.Entities is { } le)
            _locked = new LockTarget(follow(le), null);
        // Renamed is still the same Entity, so an edit under way goes on.
        if (_frameTarget.Selection is { } shown) _frameTarget.Selection = follow(shown);
        Invalidate();
    }

    public Task OpenedAsync()
    {
        _locked = null;
        _mainLock = null;
        _stale = true;
        Invalidate();
        return Task.CompletedTask;
    }

    /// <summary>Rereads the inspected values when the inspected App's World changed.</summary>
    public void WorldChanged(AppSession app, IReadOnlySet<string>? components)
    {
        if (ReferenceEquals(app, _options.World())) MarkStale();
    }

    /// <inheritdoc />
    public void State(JsonObject state) => state["inspectorLocked"] = IsLocked;

    public void Configure(JsonObject settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _collapsed.Clear();
        if (settings["inspector"] is JsonObject table)
        {
            if (table["collapsed"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (JsonNodeHelpers.TryGetString(item, out var id)) _collapsed.Add(id);
                }
            }
            _scaleLock = JsonNodeHelpers.TryGetBool(table["scaleLock"], out var sl) && sl;
            _options.Fields.LabelWidth = JsonNodeHelpers.TryGetDouble(table["labelWidth"], out var width) ? width : null;
        }
        else
        {
            _scaleLock = false;
            _options.Fields.LabelWidth = null;
        }
        Invalidate();
    }

    public void Frame(PanelFrame frame)
    {
        var world = _options.World();
        if (!ReferenceEquals(world, _inspectedApp))
        {
            var was = _locked;
            _locked = (ReferenceEquals(world, _options.Main) ? _mainLock : null) ?? LockElsewhere(_locked);
            _mainLock = ReferenceEquals(world, _options.Main) ? null : was;
            _inspectedApp = world;
            _seenIndex = world.LastIndex;
            _stale = true;
            Invalidate();
        }
        else if (!ReferenceEquals(world.LastIndex, _seenIndex))
        {
            _seenIndex = world.LastIndex;
            _stale = true;
            Invalidate();
        }
        FollowTarget(InspectedAsset(), Target());
        EditorAsync.Track(RefreshAsync(), "inspector.refresh");
        _materials.Frame(ShownMaterial());
        if (ShownPlants() is { } plants) _ground.Plants.At(plants).Frame();
        if (ShownTerrain() is { } terrain) _ground.Terrains.At(terrain).Frame();
        if (InspectedAsset() is { } path)
        {
            if (AssetId.EndsIn(path, AssetSuffixes.TileMap)) _tileMaps.At(path).Frame();
            if (AssetId.EndsIn(path, AssetSuffixes.Terrain)) _ground.Terrains.At(path).Frame();
            if (AssetId.EndsIn(path, AssetSuffixes.Plants)) _ground.Plants.At(path).Frame();
            if (AssetId.EndsIn(path, AssetSuffixes.Logic)) _logic.At(path).Frame();
            if (AssetId.EndsIn(path, AssetSuffixes.StateTree)) _stateTrees.At(path).Frame();
            if (AssetId.EndsIn(path, AssetSuffixes.Cutscene)) _options.Cutscenes?.Documents.At(path).Frame();
        }
    }

    /// <summary>Reads schemas and component/resource values for the current target when stale or changed.</summary>
    public async Task RefreshAsync()
    {
        var app = _options.World();
        var sel = Target();
        FollowTarget(InspectedAsset(), sel);
        var ids = sel.Ids;
        if (_reading || (!_stale && !_shownIds.IsDefault && _shownIds.AsSpan().SequenceEqual(ids.AsSpan())))
            return;
        _reading = true;
        _stale = false;
        var since = _writes;
        try
        {
            var schemaObj = await app.OnceAsync("registry.schema") as JsonObject;
            Dictionary<string, JsonObject> nextComps;
            Dictionary<string, JsonObject> nextRes;
            if (schemaObj is not null && ReferenceEquals(schemaObj, _cachedSchemaSource) &&
                _componentSchemas is not null && _resourceSchemas is not null)
            {
                nextComps = _componentSchemas;
                nextRes = _resourceSchemas;
            }
            else
            {
                nextComps = ParseSchemaMap(schemaObj?["components"]);
                nextRes = ParseSchemaMap(schemaObj?["resources"]);
            }

            if (sel.IsEmpty)
            {
                var resObj = await app.CallAsync("world.get_resources", new JsonObject()) as JsonObject;
                if (since == _writes && ReferenceEquals(app, _options.World()))
                {
                    _resources = ParseValueMap(resObj?["resources"]);
                    _overrides = new Dictionary<string, InstanceOverrideInfo>(StringComparer.Ordinal);
                }
            }
            else
            {
                var reads = await Task.WhenAll(sel.Ids.Select(async id =>
                {
                    try
                    {
                        var r = await app.CallAsync("world.get_components", new JsonObject { ["entity"] = id }) as JsonObject;
                        return (Id: id, Values: ParseValueMap(r?["components"]), Ok: r is not null);
                    }
                    catch (Exception ex)
                    {
                        EditorAsync.ReportIfUnexpected("inspector.get_components", ex);
                        return (Id: id, Values: new Dictionary<string, JsonNode?>(StringComparer.Ordinal), Ok: false);
                    }
                }));
                if (since == _writes && ReferenceEquals(app, _options.World()))
                {
                    var map = new Dictionary<string, Dictionary<string, JsonNode?>>(StringComparer.Ordinal);
                    foreach (var (id, vals, ok) in reads)
                    {
                        if (ok) map[id] = vals;
                    }
                    var nextOverrides = await FetchOverridesAsync(app, sel, map);
                    var stateTree = await ReadStateTreeAsync(app, map);
                    if (since == _writes && ReferenceEquals(app, _options.World()))
                    {
                        _data = map;
                        _overrides = nextOverrides;
                        _stateTreeNow = stateTree;
                    }
                }
            }

            if (ReferenceEquals(app, _options.World()))
            {
                _cachedSchemaSource = schemaObj;
                _componentSchemas = nextComps;
                _resourceSchemas = nextRes;
            }
            if (since == _writes && ReferenceEquals(app, _options.World())) _shownIds = ids;
            else _stale = true;
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("inspector.refresh", ex);
            _stale = true;
        }
        finally
        {
            if (ReferenceEquals(app, _options.World()))
                _seenIndex = app.LastIndex;
            _reading = false;
            Invalidate();
        }
    }

    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return _options.Fields.Aligned(() => BuildPanel(ctx));
    }

    private UiNode BuildPanel(BuildContext ctx)
    {
        _keyBurst = ctx.Tokens.Motion.Delay.KeyBurst;
        _shownFields = new Dictionary<string, (BoundField, FieldShape)>(StringComparer.Ordinal);

        var asset = InspectedAsset();
        var sel = Target();
        var none = sel.IsEmpty;
        var cards = new List<UiNode>();

        if (asset is not null)
        {
            cards.Add(BuildAssetView(ctx, asset));
        }
        else if (none)
        {
            foreach (var (id, value) in _resources)
            {
                if (_resourceSchemas is null || !_resourceSchemas.TryGetValue(id, out var schema) || value is null)
                    continue;
                var meta = schema["x-icicle"] as JsonObject;
                if (IsTrue(meta?["object"]) || !IsTrue(meta?["state"])) continue;
                if (JsonNodeHelpers.TryGetString(meta?["plugin"], out var plg) && plg == AppPlugin) continue;
                var fields = InspectorSchema.FieldsOf(schema);
                if (fields.IsEmpty) continue;
                var owner = new FieldOwner(OwnerKind.Resource, id, []);
                var title = InspectorSchema.ComponentTitle(id, ctx.Messages, out var localized);
                cards.Add(BuildCard(
                    ctx,
                    id,
                    title,
                    IconName.Resource,
                    () => fields.Select(f => BuildFieldNode(ctx, f, owner, [f.Key], readOnly: false)).ToArray(),
                    menu: null,
                    tooltip: new UiTooltip(title, Data: [id]),
                    titleVerbatim: !localized));
            }
        }
        else
        {
            var isReadOnly = IsSelectionReadOnly(sel);
            var hasOverrides = HasSceneInstanceOverrides(sel);
            foreach (var id in ShownComponents())
            {
                var schema = _componentSchemas![id];
                var owner = new FieldOwner(OwnerKind.Component, id, sel.Ids);
                var isInstanceCard = string.Equals(id, SceneInstanceComponent, StringComparison.Ordinal);
                var isCompOverridden = IsComponentOverridden(sel, id);
                var overridden = (hasOverrides && isInstanceCard) || isCompOverridden;
                var title = InspectorSchema.ComponentTitle(id, ctx.Messages, out var localized);
                cards.Add(BuildCard(
                    ctx,
                    id,
                    title,
                    Icons.ComponentIcon(id),
                    () =>
                    {
                        if (id == CutsceneSession.Component) return [.. BuildCutsceneFields(ctx, schema, owner, isReadOnly)];
                        var body = InspectorSchema.FieldsOf(schema)
                            .Where(f => id != StateTreeComponent || f.Key is "tree" or "enabled")
                            .Select(f => BuildFieldNode(ctx, f, owner, [f.Key], readOnly: isReadOnly))
                            .ToList();
                        if (isInstanceCard && hasOverrides && !isReadOnly)
                            body.Add(BuildSceneOverridesActions(ctx));
                        if (id == StateTreeComponent) body.AddRange(StateTreeNow(ctx));
                        if (id == PlantsComponent && ShownPlants() is { } plants) body.AddRange(BuildPlants(ctx, plants));
                        if (id == TerrainComponent && ShownTerrain() is { } terrain) body.AddRange(BuildTerrain(ctx, terrain));
                        return body;
                    },
                    menu: isReadOnly ? null : BuildCardMenu(id, isCompOverridden, hasOverrides),
                    tooltip: new UiTooltip(title, Data: [id]),
                    highlighted: overridden,
                    titleVerbatim: !localized));
                if (id == CutsceneSession.Component && _options.Cutscenes is { Open: { } open } cutscenes && sel.Ids is [var player] && cutscenes.Player == player)
                    cards.AddRange(BuildCutscene(ctx, open.Path));
            }
            if (ShownMaterial() is { } mat)
            {
                var (aname, atip) = AssetLabelAndTooltip(ctx, mat);
                cards.Add(BuildCard(
                    ctx,
                    $"material:{mat}",
                    _options.Assets.NameOf(mat),
                    _options.Assets.KindLookOf("icicle.material").Icon,
                    () => BuildMaterialBody(ctx, mat),
                    menu: null,
                    accessibleName: aname,
                    tooltip: atip));
            }
        }

        if (!none && !IsSelectionReadOnly(sel))
            cards.Add(BuildAddComponentButton(ctx));

        return new UiNode
        {
            Key = PanelIds.Inspector,
            Style = new UiStyle { FlexGrow = 1.0, MinHeight = 0.0, FlexDirection = FlexDirection.Column },
            Children =
            [
                asset is not null
                    ? BuildAssetHeader(ctx, asset)
                    : none
                        ? BuildSceneHeader(ctx)
                        : BuildEntityHeader(ctx, sel),
                new UiNode
                {
                    Key = "inspector-body",
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        FlexBasis = 0.0,
                        MinHeight = 0.0,
                        Overflow = OverflowMode.Scroll,
                        ScrollAxis = ScrollAxis.Y,
                        FlexDirection = FlexDirection.Column,
                    },
                    Children = cards,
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
                Key: "inspector-lock",
                Icon: IconName.Lock,
                Tooltip: ctx.CommandTooltip("inspector.toggle-lock"),
                On: _locked is not null,
                OnClick: e => EditorAsync.Track(_registry?.RunAsync("inspector.toggle-lock", null, CommandSource.Button, interactive: false), "cmd:inspector.toggle-lock"))),
        ];
    }

    /// <summary>Registers all 10 <c>inspector.*</c> commands into <paramref name="commands"/>.</summary>
    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;

        var componentArgs = JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["component"] = JsonSchemaValidator.StringSchema() },
            required: ["component"]);
        var fieldArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["field"] = JsonSchemaValidator.StringSchema(),
        });

        Func<MessageCatalog, string>? NeedsTarget(CommandContext _) =>
            Target().IsEmpty ? static m => m.Get(I18nKeys.CommandsRequiresSelection) : null;

        async Task<JsonNode?> ApplyOpsAsync(CommandContext ctx, JsonArray ops)
        {
            _writes++;
            if (ops.Count > 0)
                await ctx.CallAsync(ctx.World, "world.apply", new JsonObject { ["ops"] = ops });
            _stale = true;
            Invalidate();
            return null;
        }

        commands.Register(new EditorCommand(
            Id: "inspector.add-component",
            Title: static m => m.Get(I18nKeys.CommandsInspectorAddComponent),
            Run: (ctx, args) =>
            {
                var comp = ((JsonObject)args!)["component"]!.GetValue<string>();
                var ops = new JsonArray();
                foreach (var e in EntitiesHaving(comp, has: false))
                {
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "insert",
                        ["entity"] = e,
                        ["components"] = new JsonObject { [comp] = new JsonObject() },
                    });
                }
                return ApplyOpsAsync(ctx, ops);
            })
        {
            Icon = IconName.Add,
            ParamsSchema = (JsonObject)componentArgs.DeepClone(),
            Enabled = NeedsTarget,
            Ask = async ctx =>
            {
                var present = new HashSet<string>(CommonComponents(), StringComparer.Ordinal);
                var items = new List<QuickPickItem<JsonObject>>();
                if (_componentSchemas is not null)
                {
                    foreach (var (id, s) in _componentSchemas)
                    {
                        var meta = s["x-icicle"] as JsonObject;
                        if (present.Contains(id) || HiddenComponents.Contains(id) || IsTrue(meta?["derived"]) || IsTrue(meta?["object"]))
                            continue;
                        items.Add(new QuickPickItem<JsonObject>(
                            Id: id,
                            Value: new JsonObject { ["component"] = id },
                            Label: m => InspectorSchema.ComponentTitle(id, m, out _),
                            Icon: Icons.ComponentIcon(id),
                            Keys: _ => id));
                    }
                }
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.InspectorSearchComponents),
                    Items: items,
                    Anchor: ctx.Source == CommandSource.Button ? _addFromNodeId : null));
                return picked && value is not null ? (true, value) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "inspector.remove-component",
            Title: static m => m.Get(I18nKeys.CommandsInspectorRemoveComponent),
            Run: (ctx, args) =>
            {
                var comp = ((JsonObject)args!)["component"]!.GetValue<string>();
                var ops = new JsonArray();
                foreach (var e in EntitiesHaving(comp, has: true))
                {
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "remove",
                        ["entity"] = e,
                        ["components"] = JsonUtil.StringArray([comp]),
                    });
                }
                return ApplyOpsAsync(ctx, ops);
            })
        {
            Icon = IconName.Remove,
            Palette = false,
            ParamsSchema = (JsonObject)componentArgs.DeepClone(),
        });

        commands.Register(new EditorCommand(
            Id: "inspector.reset-component",
            Title: static m => m.Get(I18nKeys.CommandsInspectorResetComponent),
            Run: (ctx, args) =>
            {
                var comp = ((JsonObject)args!)["component"]!.GetValue<string>();
                var ops = new JsonArray();
                foreach (var e in EntitiesHaving(comp, has: true))
                {
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "insert",
                        ["entity"] = e,
                        ["components"] = new JsonObject { [comp] = new JsonObject() },
                    });
                }
                return ApplyOpsAsync(ctx, ops);
            })
        {
            Icon = IconName.Reset,
            Palette = false,
            ParamsSchema = (JsonObject)componentArgs.DeepClone(),
        });

        commands.Register(new EditorCommand(
            Id: "inspector.copy-component",
            Title: static m => m.Get(I18nKeys.CommandsInspectorCopyComponent),
            Run: async (ctx, args) =>
            {
                var comp = ((JsonObject)args!)["component"]!.GetValue<string>();
                var sel = Target();
                var entity = sel.Active ?? (sel.Ids.Length > 0 ? sel.Ids[0] : null);
                if (entity is null)
                    throw new InvalidOperationException("Nothing is selected to copy a Component of.");
                var resp = await ctx.CallAsync(ctx.World, "scene.copy_components", new JsonObject
                {
                    ["entity"] = entity,
                    ["components"] = JsonUtil.StringArray([comp]),
                }) as JsonObject;
                var text = JsonNodeHelpers.TryGetString(resp?["text"], out var t) ? t : string.Empty;
                _copied = new CopiedComponent(comp, text);
                _options.Surface()?.Copy(text);
                ctx.Status(m => m.Format(I18nKeys.InspectorCopied, ("name", InspectorSchema.ComponentTitle(comp, m, out _))));
                return new JsonObject { ["text"] = text };
            })
        {
            Icon = IconName.Copy,
            Palette = false,
            ParamsSchema = (JsonObject)componentArgs.DeepClone(),
        });

        commands.Register(new EditorCommand(
            Id: "inspector.paste-component-values",
            Title: static m => m.Get(I18nKeys.CommandsInspectorPasteComponentValues),
            Run: async (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var comp = obj["component"]!.GetValue<string>();
                var snippet = JsonNodeHelpers.TryGetString(obj["text"], out var t)
                    ? t
                    : (_copied is not null && string.Equals(_copied.Component, comp, StringComparison.Ordinal) ? _copied.Text : null);
                if (snippet is null)
                    throw new InvalidOperationException($"No values of {comp} were copied.");
                _writes++;
                await ctx.CallAsync(ctx.World, "scene.paste_components", new JsonObject
                {
                    ["entities"] = JsonUtil.StringArray(EntitiesHaving(comp, has: true)),
                    ["text"] = snippet,
                    ["components"] = JsonUtil.StringArray([comp]),
                });
                _stale = true;
                Invalidate();
                return null;
            })
        {
            Icon = IconName.Paste,
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["component"] = JsonSchemaValidator.StringSchema(),
                    ["text"] = JsonSchemaValidator.StringSchema(),
                },
                required: ["component"]),
        });

        commands.Register(new EditorCommand(
            Id: "inspector.toggle-lock",
            Title: static m => m.Get(I18nKeys.CommandsInspectorToggleLock),
            Run: (_, args) =>
            {
                bool explicitVal = false;
                var hasExplicit = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["locked"], out explicitVal);
                var want = hasExplicit ? explicitVal : _locked is null;
                if (!want)
                {
                    _locked = null;
                }
                else if (_locked is null)
                {
                    var asset = _options.Asset();
                    _locked = asset is not null ? new LockTarget(null, asset) : new LockTarget(_options.Selection(), null);
                }
                _mainLock = null;
                _stale = true;
                Invalidate();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Lock,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["locked"] = JsonSchemaValidator.BoolSchema(),
            }),
            Checked = _ => _locked is not null,
        });

        commands.Register(new EditorCommand(
            Id: "inspector.reset-value",
            Title: static m => m.Get(I18nKeys.CommandsInspectorResetValue),
            Run: async (ctx, args) =>
            {
                var f = ResolveField(args);
                if (f is not { } found) return null;
                var shown = ToDisplay(found.Shape, found.Bound.Default);
                await EditJsonAsync(found.Bound, found.Shape, new FieldEdit<JsonNode?>(FieldPhase.Set, _ => shown?.DeepClone()), ctx.Group);
                return null;
            })
        {
            Icon = IconName.Reset,
            Palette = false,
            ParamsSchema = (JsonObject)fieldArgs.DeepClone(),
        });

        commands.Register(new EditorCommand(
            Id: "inspector.copy-value",
            Title: static m => m.Get(I18nKeys.CommandsInspectorCopyValue),
            Run: (ctx, args) =>
            {
                var f = ResolveField(args);
                if (f is not { } found) return Task.FromResult<JsonNode?>(null);
                var val = ReadUniformDisplayValue(found.Bound, found.Shape);
                return Task.FromResult<JsonNode?>(CopyWithReceipt(ctx, found.Bound, FormatDisplayText(val)));
            })
        {
            Icon = IconName.Copy,
            ParamsSchema = (JsonObject)fieldArgs.DeepClone(),
        });

        commands.Register(new EditorCommand(
            Id: "inspector.paste-value",
            Title: static m => m.Get(I18nKeys.CommandsInspectorPasteValue),
            Run: async (ctx, args) =>
            {
                var f = ResolveField(args);
                if (f is not { } found) return null;
                var rawText = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["text"], out var explicitText)
                    ? explicitText
                    : (_options.Surface() is { } surf ? await surf.PasteAsync() : string.Empty);
                var parsed = await ParseFieldTextAsync(found.Shape, found.Bound.Label, rawText);
                await EditJsonAsync(found.Bound, found.Shape, new FieldEdit<JsonNode?>(FieldPhase.Set, _ => parsed?.DeepClone()), ctx.Group);
                return null;
            })
        {
            Icon = IconName.Paste,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["field"] = JsonSchemaValidator.StringSchema(),
                ["text"] = JsonSchemaValidator.StringSchema(),
            }),
        });

        commands.Register(new EditorCommand(
            Id: "inspector.copy-field-path",
            Title: static m => m.Get(I18nKeys.CommandsInspectorCopyFieldPath),
            Run: (ctx, args) =>
            {
                var f = ResolveField(args);
                if (f is not { } found) return Task.FromResult<JsonNode?>(null);
                var full = $"{found.Bound.Owner.Id}.{string.Join('.', found.Bound.Path)}";
                return Task.FromResult<JsonNode?>(CopyWithReceipt(ctx, found.Bound, full));
            })
        {
            Icon = IconName.Copy,
            Palette = false,
            ParamsSchema = (JsonObject)fieldArgs.DeepClone(),
        });

        var optionalComponentArgs = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["component"] = JsonSchemaValidator.StringSchema(),
        });

        Func<MessageCatalog, string>? NeedsInstanceOverrides(CommandContext ctx) =>
            NeedsTarget(ctx) ?? (!HasSceneInstanceOverrides(Target()) || !ReferenceEquals(_options.World(), _options.Main)
                ? static m => m.Get(I18nKeys.InspectorRequiresOverrides)
                : null);

        commands.Register(new EditorCommand(
            Id: "inspector.revert-override",
            Title: static m => m.Get(I18nKeys.CommandsInspectorRevertOverride),
            Run: async (ctx, args) =>
            {
                var sel = Target();
                var comp = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["component"], out var c) && c.Length > 0
                    ? c
                    : null;
                var derived = EditableDerivedChildrenOf(sel);
                var targets = comp is not null ? derived : (derived.Count > 0 ? derived : InstanceRootsOf(sel));
                _writes++;
                try
                {
                    foreach (var entityId in targets)
                    {
                        var req = new JsonObject { ["entity"] = entityId };
                        if (comp is not null) req["component"] = comp;
                        await ctx.CallAsync(ctx.World, "scene.instance_revert_override", req);
                    }
                    ctx.Status(static m => m.Get(I18nKeys.InspectorRevertedOverride));
                }
                finally
                {
                    _stale = true;
                    Invalidate();
                }
                return null;
            })
        {
            Icon = IconName.Reset,
            Palette = false,
            ParamsSchema = (JsonObject)optionalComponentArgs.DeepClone(),
            Enabled = NeedsInstanceOverrides,
        });

        commands.Register(new EditorCommand(
            Id: "inspector.revert-all-overrides",
            Title: static m => m.Get(I18nKeys.CommandsInspectorRevertAllOverrides),
            Run: async (ctx, _) =>
            {
                var roots = InstanceRootsOf(Target());
                _writes++;
                try
                {
                    foreach (var rootId in roots)
                    {
                        await ctx.CallAsync(ctx.World, "scene.instance_revert_override", new JsonObject
                        {
                            ["entity"] = rootId,
                        });
                    }
                    ctx.Status(static m => m.Get(I18nKeys.InspectorRevertedAllOverrides));
                }
                finally
                {
                    _stale = true;
                    Invalidate();
                }
                return null;
            })
        {
            Icon = IconName.Reset,
            Enabled = NeedsInstanceOverrides,
        });

        commands.Register(new EditorCommand(
            Id: "inspector.apply-overrides-to-source",
            Title: static m => m.Get(I18nKeys.CommandsInspectorApplyOverridesToSource),
            Run: async (ctx, args) =>
            {
                var sel = Target();
                var comp = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["component"], out var c) && c.Length > 0
                    ? c
                    : null;
                var targets = comp is not null ? EditableDerivedChildrenOf(sel) : InstanceRootsOf(sel);
                var appliedAny = false;
                _writes++;
                try
                {
                    foreach (var targetId in targets)
                    {
                        var req = new JsonObject { ["entity"] = targetId };
                        if (comp is not null) req["component"] = comp;
                        try
                        {
                            await ctx.CallAsync(ctx.World, "scene.instance_apply_to_source", req);
                        }
                        catch (IcicleError ex) when (JsonNodeHelpers.TryGetBool(ex.Data?["written"], out var written) && written)
                        {
                            // The source file changed even though its reload failed, so older Undo entries no longer apply.
                            appliedAny = true;
                            throw;
                        }
                        appliedAny = true;
                    }
                    ctx.Status(static m => m.Get(I18nKeys.InspectorAppliedToSource));
                }
                finally
                {
                    if (appliedAny)
                        _options.Main.Undo.Clear();
                    _stale = true;
                    Invalidate();
                }
                return null;
            })
        {
            Icon = IconName.Save,
            ParamsSchema = (JsonObject)optionalComponentArgs.DeepClone(),
            Enabled = NeedsInstanceOverrides,
        });
    }

    private CommandContext? Context() => _registry?.CreateContext(CommandSource.Button, interactive: true);

    // Compares the target by value without building per-id strings, so an unchanged large selection costs nothing per frame.
    private void FollowTarget(string? asset, Selection<string> sel)
    {
        var (lastAsset, lastSel, lastLocked) = _frameTarget;
        var locked = _locked is not null;
        if (lastSel is not null && string.Equals(asset, lastAsset, StringComparison.Ordinal) && locked == lastLocked &&
            (ReferenceEquals(sel, lastSel) || sel.SequenceEquals(lastSel, StringComparer.Ordinal)))
            return;
        _options.Fields.EndEdit(PanelIds.Inspector);
        _sound.Stop();
        _frameTarget = (asset, sel, locked);
        Invalidate();
    }

    private string? InspectedAsset() =>
        _locked is not null ? _locked.Asset : _options.Asset();

    private Selection<string> Target() =>
        InspectedAsset() is not null ? SelectionOps.Empty : (_locked?.Entities ?? _options.Selection());

    private string? ShownMaterial()
    {
        var asset = InspectedAsset();
        if (asset is not null) return MaterialFiles.IsMaterialFile(asset) ? asset : null;
        var sel = Target();
        if (sel.Ids.Length != 1) return null;
        if (_data.TryGetValue(sel.Ids[0], out var comps) &&
            comps.TryGetValue(MeshRendererComponent, out var mr) &&
            mr is JsonObject mo &&
            JsonNodeHelpers.TryGetString(mo["material"], out var matRef))
        {
            var path = _options.Assets.PathOf(matRef);
            return path is not null && MaterialFiles.IsMaterialFile(path) ? path : null;
        }
        return null;
    }

    private static string? DerivedRelativePath(EntityIndex idx, ulong entity)
    {
        var root = idx.Promoted(entity);
        if (root == entity) return null;
        var childSid = idx.SceneIdOf(entity);
        if (string.IsNullOrEmpty(childSid)) return null;
        var rootSid = idx.SceneIdOf(root);
        if (!string.IsNullOrEmpty(rootSid) &&
            childSid.StartsWith(rootSid, StringComparison.Ordinal) &&
            childSid.Length > rootSid.Length &&
            childSid[rootSid.Length] == '/')
        {
            return childSid[(rootSid.Length + 1)..];
        }
        return childSid;
    }

    private static bool IsEditableSceneInstanceRoot(EntityIndex idx, ulong entity)
    {
        var comps = idx.ComponentsOf(entity);
        return comps.Contains(SceneInstanceComponent, StringComparer.Ordinal) &&
               !comps.Contains(SubSceneComponent, StringComparer.Ordinal);
    }

    private string? InstanceRootIdOf(string entityId, EntityIndex? idx, Dictionary<string, Dictionary<string, JsonNode?>>? dataMap = null)
    {
        if (idx is not null && idx.EntityOf(entityId) is { } e)
        {
            var root = idx.Promoted(e);
            if (root != e)
                return IsEditableSceneInstanceRoot(idx, root) ? idx.IdOf(root) : null;
            return IsEditableSceneInstanceRoot(idx, e) ? idx.IdOf(e) : null;
        }
        var map = dataMap ?? _data;
        if (map.TryGetValue(entityId, out var comps) &&
            comps.ContainsKey(SceneInstanceComponent) &&
            !comps.ContainsKey(SubSceneComponent))
        {
            return entityId;
        }
        return null;
    }

    private List<string> InstanceRootsOf(Selection<string> sel)
    {
        var idx = _options.World().LastIndex;
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in sel.Ids)
        {
            var rootId = InstanceRootIdOf(id, idx);
            if (rootId is not null && seen.Add(rootId))
                roots.Add(rootId);
        }
        return roots;
    }

    private List<string> EditableDerivedChildrenOf(Selection<string> sel)
    {
        var idx = _options.World().LastIndex;
        var targets = new List<string>();
        if (idx is null) return targets;
        foreach (var id in sel.Ids)
        {
            if (idx.EntityOf(id) is not { } e) continue;
            var root = idx.Promoted(e);
            if (root != e && IsEditableSceneInstanceRoot(idx, root) && DerivedRelativePath(idx, e) is not null)
                targets.Add(id);
        }
        return targets;
    }

    private async Task<Dictionary<string, InstanceOverrideInfo>> FetchOverridesAsync(
        AppSession app,
        Selection<string> sel,
        Dictionary<string, Dictionary<string, JsonNode?>> dataMap)
    {
        var idx = app.LastIndex;
        if (idx is null && !sel.IsEmpty)
        {
            try
            {
                idx = await app.IndexAsync();
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("inspector.index", ex);
            }
        }
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in sel.Ids)
        {
            var rootId = InstanceRootIdOf(id, idx, dataMap);
            if (rootId is not null && seen.Add(rootId))
                roots.Add(rootId);
        }
        var result = new Dictionary<string, InstanceOverrideInfo>(StringComparer.Ordinal);
        if (roots.Count == 0) return result;

        var fetched = await Task.WhenAll(roots.Select(async rootId =>
        {
            try
            {
                var resp = await app.CallAsync("scene.instance_overrides", new JsonObject { ["entity"] = rootId }) as JsonObject;
                if (resp is not null && resp.ContainsKey("hasOverrides"))
                    return ParseOverrideInfo(rootId, resp);
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("inspector.instance_overrides", ex);
            }

            if (dataMap.TryGetValue(rootId, out var comps))
            {
                if (comps.TryGetValue(SceneOverridesComponent, out var ovNode) && ovNode is JsonObject ovObj)
                    return ParseOverrideObject(rootId, ovObj);
            }
            return new InstanceOverrideInfo(rootId, HasOverrides: false, new Dictionary<string, HashSet<string>>(StringComparer.Ordinal), []);
        }));

        foreach (var info in fetched)
            result[info.InstanceId] = info;
        return result;
    }

    private static InstanceOverrideInfo ParseOverrideInfo(string rootId, JsonObject resp)
    {
        var hasOverrides = JsonNodeHelpers.TryGetBool(resp["hasOverrides"], out var ho) && ho;
        var stale = ImmutableArray.CreateBuilder<string>();
        if (resp["staleTargets"] is JsonArray staleArr)
        {
            foreach (var item in staleArr)
            {
                if (JsonNodeHelpers.TryGetString(item, out var s)) stale.Add(s);
            }
        }
        var parsed = resp["overrides"] is JsonObject ovObj
            ? ParseOverrideObject(rootId, ovObj)
            : new InstanceOverrideInfo(rootId, hasOverrides, new Dictionary<string, HashSet<string>>(StringComparer.Ordinal), []);
        return parsed with { HasOverrides = hasOverrides || parsed.HasOverrides, StaleTargets = stale.ToImmutable() };
    }

    private static InstanceOverrideInfo ParseOverrideObject(string rootId, JsonObject ovObj)
    {
        var byPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (ovObj["entities"] is JsonObject entitiesObj)
        {
            foreach (var (relPath, node) in entitiesObj)
            {
                if (node is not JsonObject entOv) continue;
                var comps = new HashSet<string>(StringComparer.Ordinal);
                if (entOv["set"] is JsonObject setObj)
                {
                    foreach (var (cid, _) in setObj) comps.Add(cid);
                }
                if (entOv["add"] is JsonObject addObj)
                {
                    foreach (var (cid, _) in addObj) comps.Add(cid);
                }
                if (entOv["remove"] is JsonArray remArr)
                {
                    foreach (var item in remArr)
                    {
                        if (JsonNodeHelpers.TryGetString(item, out var cid)) comps.Add(cid);
                    }
                }
                if (comps.Count > 0) byPath[relPath] = comps;
            }
        }
        var hasAny = byPath.Count > 0 ||
            (ovObj["removedEntities"] is JsonArray ra && ra.Count > 0) ||
            (ovObj["addedEntities"] is JsonArray aa && aa.Count > 0);
        return new InstanceOverrideInfo(rootId, hasAny, byPath, []);
    }

    private bool IsSelectionDerived(Selection<string> sel)
    {
        var idx = _options.World().LastIndex;
        if (idx is null) return false;
        foreach (var id in sel.Ids)
        {
            if (idx.EntityOf(id) is { } e && idx.Promoted(e) != e)
                return true;
        }
        return false;
    }

    private bool IsSelectionReadOnly(Selection<string> sel)
    {
        var idx = _options.World().LastIndex;
        if (idx is null) return false;
        var inEditMode = ReferenceEquals(_options.World(), _options.Main);
        foreach (var id in sel.Ids)
        {
            if (idx.EntityOf(id) is not { } e) continue;
            var root = idx.Promoted(e);
            if (root == e) continue;
            if (!inEditMode || !IsEditableSceneInstanceRoot(idx, root) || DerivedRelativePath(idx, e) is null)
                return true;
        }
        return false;
    }

    private bool HasSceneInstanceOverrides(Selection<string> sel)
    {
        var idx = _options.World().LastIndex;
        foreach (var id in sel.Ids)
        {
            if (idx is not null && idx.EntityOf(id) is { } e)
            {
                var root = idx.Promoted(e);
                if (!IsEditableSceneInstanceRoot(idx, root)) continue;
            }
            var rootId = InstanceRootIdOf(id, idx);
            if (rootId is not null && _overrides.TryGetValue(rootId, out var info) && info.HasOverrides)
                return true;
            if (_data.TryGetValue(id, out var comps) && !comps.ContainsKey(SubSceneComponent))
            {
                if (comps.ContainsKey(SceneOverridesComponent))
                    return true;
                if (comps.TryGetValue(SceneInstanceComponent, out var node) &&
                    node is JsonObject obj &&
                    obj["overrides"] is JsonObject ov &&
                    ov.Count > 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private bool IsComponentOverridden(Selection<string> sel, string componentId)
    {
        var idx = _options.World().LastIndex;
        if (idx is null) return false;
        foreach (var id in sel.Ids)
        {
            if (idx.EntityOf(id) is not { } e) continue;
            var root = idx.Promoted(e);
            if (root == e || !IsEditableSceneInstanceRoot(idx, root)) continue;
            var relPath = DerivedRelativePath(idx, e);
            if (relPath is null) continue;
            var rootId = idx.IdOf(root);
            if (_overrides.TryGetValue(rootId, out var info) &&
                info.ComponentsByRelPath.TryGetValue(relPath, out var overriddenComps) &&
                overriddenComps.Contains(componentId))
            {
                return true;
            }
        }
        return false;
    }

    private IReadOnlyList<string> OwnerIds(FieldOwner owner) =>
        owner.Kind == OwnerKind.Component ? owner.Entities : [owner.Id];

    private JsonNode? RawOwnerValue(FieldOwner owner, string id) => owner.Kind switch
    {
        OwnerKind.Resource => _resources.GetValueOrDefault(owner.Id),
        OwnerKind.Material => _materials.At(owner.Id).Doc,
        OwnerKind.StateTree => StateTreeJson(owner.Id),
        OwnerKind.Plants => PlantsJson(owner.Id),
        OwnerKind.Cutscene => CutsceneJson(owner.Id),
        _ => _data.TryGetValue(id, out var map) ? map.GetValueOrDefault(owner.Id) : null,
    };

    private JsonNode? ValueAt(FieldOwner owner, string[] path, JsonNode? fallback, string id)
    {
        var found = GetIn(RawOwnerValue(owner, id), path);
        return found ?? (owner.Kind is OwnerKind.Material or OwnerKind.StateTree or OwnerKind.Cutscene or OwnerKind.Plants ? fallback : null);
    }

    private List<string> CommonComponents()
    {
        var sel = Target();
        var primary = sel.Active ?? (sel.Ids.Length > 0 ? sel.Ids[0] : string.Empty);
        if (!_data.TryGetValue(primary, out var first)) return [];
        return first.Keys
            .Where(c => sel.Ids.All(id => _data.TryGetValue(id, out var m) && m.ContainsKey(c)))
            .ToList();
    }

    private List<string> ShownComponents() =>
        CommonComponents()
            .Where(c =>
            {
                if (HiddenComponents.Contains(c) || _componentSchemas is null || !_componentSchemas.TryGetValue(c, out var s))
                    return false;
                var meta = s["x-icicle"] as JsonObject;
                return !IsTrue(meta?["derived"]) && !IsTrue(meta?["object"]);
            })
            .ToList();

    private List<string> EntitiesHaving(string component, bool has) =>
        Target().Ids
            .Where(e => (_data.TryGetValue(e, out var m) && m.ContainsKey(component)) == has)
            .ToList();

    private static LockTarget? LockElsewhere(LockTarget? target)
    {
        if (target is null || target.Asset is not null || target.Entities is not { } sel || sel.IsEmpty)
            return target;
        var kept = sel.Ids.Where(static id => !SelectionIds.TryParseEntityNumber(id, out _)).ToArray();
        return kept.Length == 0 ? null : new LockTarget(SelectionOps.Of(kept, sel.Active, StringComparer.Ordinal), null);
    }

    // What the panel shows is ahead of the World, so it rereads when the App refuses or a Scene Override moves with it.
    private async Task SendOpsAsync(AppSession app, JsonArray ops, IUndoRecorder group)
    {
        if (ops.Count == 0) return;
        try
        {
            await app.ApplyAsync(ops, group);
            if (IsSelectionDerived(Target()))
                _stale = true;
        }
        catch
        {
            _stale = true;
            throw;
        }
    }

    private JsonArray BuildWorldOps(BoundField field, Func<string, JsonNode?> valueFor)
    {
        _writes++;
        var ops = new JsonArray();
        if (field.Owner.Kind == OwnerKind.Resource)
        {
            var next = SetIn(_resources.GetValueOrDefault(field.Owner.Id), field.Path, valueFor(field.Owner.Id));
            _resources[field.Owner.Id] = next;
            ops.Add((JsonNode)new JsonObject
            {
                ["op"] = "set_resource",
                ["resource"] = field.Owner.Id,
                ["value"] = next?.DeepClone(),
            });
            return ops;
        }

        foreach (var entity in field.Owner.Entities)
        {
            var v = valueFor(entity);
            if (!_data.TryGetValue(entity, out var map))
            {
                map = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                _data[entity] = map;
            }
            map[field.Owner.Id] = SetIn(map.GetValueOrDefault(field.Owner.Id), field.Path, v?.DeepClone());
            ops.Add((JsonNode)new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = entity,
                ["components"] = new JsonObject { [field.Owner.Id] = PatchOf(field.Path, v?.DeepClone()) },
            });
        }
        return ops;
    }

    private Task EditJsonAsync(
        BoundField bound,
        FieldShape shape,
        FieldEdit<JsonNode?> edit,
        IUndoRecorder? into = null)
    {
        UndoLabel label = m => m.Format(
            I18nKeys.InspectorChange,
            ("field", InspectorSchema.FieldLabel(bound.Owner.SchemaOwnerId, bound.Field, m, out _)));
        if (bound.Owner.Kind == OwnerKind.Material)
            return EditDocumentAsync(_materials.At(bound.Owner.Id), static doc => doc, static json => json);
        if (bound.Owner.Kind == OwnerKind.StateTree)
            return EditDocumentAsync(_stateTrees.At(bound.Owner.Id), tree => WithWholeArray(tree.ToJson(), bound.Path), StateTree.Parse);
        if (bound.Owner.Kind == OwnerKind.Plants)
            return EditDocumentAsync(_ground.Plants.At(bound.Owner.Id), KindsJson, json => WithKinds(_ground.Plants.At(bound.Owner.Id).File!, json));
        if (bound.Owner.Kind == OwnerKind.Cutscene)
            return EditDocumentAsync(_options.Cutscenes!.Documents.At(bound.Owner.Id), CutsceneEditor.ToFields, json => ReadCutscene(bound, json));

        var world = _inspectedApp ?? _options.World();
        var ids = OwnerIds(bound.Owner);
        var worldTarget = new DelegateFieldTarget<JsonNode?, Dictionary<string, JsonNode?>, JsonArray>(
            key: bound.Key,
            label: label,
            undo: world.Undo,
            start: () =>
            {
                var snap = new Dictionary<string, JsonNode?>(ids.Count, StringComparer.Ordinal);
                foreach (var id in ids)
                    snap[id] = ToDisplay(shape, GetIn(RawOwnerValue(bound.Owner, id), bound.Path));
                return snap;
            },
            next: (from, apply) => BuildWorldOps(bound, id => ToWire(shape, apply(from.GetValueOrDefault(id)?.DeepClone()))),
            preview: (ops, group) => SendOpsAsync(world, ops, group),
            write: (ops, group) => SendOpsAsync(world, ops, group),
            revert: () =>
            {
                _stale = true;
                Invalidate();
                return Task.CompletedTask;
            });
        var task = _gestures.EditAsync(worldTarget, edit, into);
        Invalidate();
        return task;

        Task EditDocumentAsync<T>(AssetDocument<T> doc, Func<T, JsonObject> encode, Func<JsonObject, T> decode) where T : class
        {
            if (!doc.HasFile || doc.File is null) return Task.CompletedTask;
            var edited = _gestures.EditAsync(new DelegateFieldTarget<JsonNode?, JsonNode?, T>(
                key: bound.Key,
                label: label,
                undo: _options.Main.Undo,
                start: () => ToDisplay(shape, GetIn(encode(doc.File), bound.Path) ?? bound.Default),
                next: (from, apply) =>
                {
                    try
                    {
                        return decode((JsonObject)(SetIn(encode(doc.File), bound.Path, ToWire(shape, apply(from?.DeepClone()))) ?? new JsonObject()));
                    }
                    catch (FormatException) when (edit.Phase is FieldPhase.Drag or FieldPhase.End && doc.Doc is not null)
                    {
                        // A drag stops at the last value that the file can have.
                        return doc.Doc;
                    }
                },
                preview: (next, _) =>
                {
                    doc.Preview(next);
                    return Task.CompletedTask;
                },
                write: (next, group) => doc.CommitAsync(next, group),
                revert: () => doc.RevertAsync()), edit, into);
            Invalidate();
            return edited;
        }
    }

    private UiNode BuildFieldNode(BuildContext ctx, SchemaField f, FieldOwner owner, string[] path, bool readOnly)
    {
        var displayLabel = InspectorSchema.FieldLabel(owner.SchemaOwnerId, f, ctx.Messages, out var localized);
        var node = BuildFieldControl(ctx, f, displayLabel, localized, owner, path, readOnly);
        if (f.Shape is GroupFieldShape) return node;
        var key = $"{owner.Id}/{string.Join('/', path)}";
        var bound = new BoundField(key, displayLabel, f, owner, path, f.Default);
        _shownFields[key] = (bound, f.Shape);

        IReadOnlyList<MenuEntry> MenuEntries()
        {
            var args = new JsonObject { ["field"] = key };
            var reset = new MenuCommand("inspector.reset-value", (JsonObject)args.DeepClone());
            var paste = new MenuCommand("inspector.paste-value", (JsonObject)args.DeepClone());
            var copyPath = new MenuCommand("inspector.copy-field-path", (JsonObject)args.DeepClone());

            if (f.Shape is AssetFieldShape)
            {
                var vals = OwnerIds(owner).Select(id => ValueAt(owner, path, null, id)).ToList();
                var m = InspectorSchema.Merge(vals);
                if (!m.IsMixed && !m.HasElementMix && JsonNodeHelpers.TryGetString(m.Uniform, out var refStr) && refStr.Length > 0)
                {
                    return
                    [
                        reset,
                        paste,
                        MenuEntry.Separator,
                        .. AssetReferenceMenu.Entries(_options.Assets.ShownDetailed(refStr), refStr),
                        MenuEntry.Separator,
                        copyPath,
                    ];
                }
            }
            return [reset, new MenuCommand("inspector.copy-value", (JsonObject)args.DeepClone()), paste, copyPath];
        }

        return node with
        {
            OnRightClick = e => _options.Menus.Context(MenuEntries(), e.X, e.Y, e.Keyboard),
        };
    }

    private UiNode BuildFieldControl(
        BuildContext ctx,
        SchemaField f,
        string displayLabel,
        bool localized,
        FieldOwner owner,
        string[] path,
        bool readOnly)
    {
        var key = $"{owner.Id}/{string.Join('/', path)}";
        var bound = new BoundField(key, displayLabel, f, owner, path, f.Default);
        var labelTooltip = new UiTooltip(displayLabel, Description: f.Description, Data: [f.Key]);
        var labelVerbatim = !localized;
        var disabled = readOnly ? ctx.Messages.Get(I18nKeys.InspectorNotEditable) : null;
        var ids = OwnerIds(owner);
        var shownValues = ids.Select(id => ToDisplay(f.Shape, ValueAt(owner, path, f.Default, id))).ToList();
        var merged = InspectorSchema.Merge(shownValues);
        var defShown = ToDisplay(f.Shape, f.Default);

        switch (f.Shape)
        {
            case NumberFieldShape num:
            {
                var val = merged.IsMixed || !JsonNodeHelpers.TryGetDouble(merged.Uniform, out var d)
                    ? FieldValue<double>.Mixed
                    : FieldValue<double>.Of(d);
                double? def = JsonNodeHelpers.TryGetDouble(defShown, out var dd) ? dd : null;
                return _options.Fields.Number(ctx, new NumberFieldSpec(
                    key, displayLabel, val,
                    e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(
                        e.Phase, cur => JsonValue.Create(e.Apply(JsonNodeHelpers.TryGetDouble(cur, out var cv) ? cv : 0.0)))), "inspector.edit_number"),
                    num.Spec, def, disabled, labelTooltip, labelVerbatim));
            }
            case VectorFieldShape or RotationFieldShape:
            {
                var n = f.Shape is VectorFieldShape vs ? vs.Size : 3;
                var elemVals = new FieldValue<double>[n];
                for (var i = 0; i < n; i++)
                {
                    if (merged.HasElementMix && i < merged.Elements.Length)
                    {
                        var (isMix, node) = merged.Elements[i];
                        elemVals[i] = isMix || !JsonNodeHelpers.TryGetDouble(node, out var ev)
                            ? FieldValue<double>.Mixed
                            : FieldValue<double>.Of(ev);
                    }
                    else if (!merged.IsMixed && merged.Uniform is JsonArray ua && i < ua.Count &&
                             JsonNodeHelpers.TryGetDouble(ua[i], out var uv))
                    {
                        elemVals[i] = FieldValue<double>.Of(uv);
                    }
                    else
                    {
                        elemVals[i] = FieldValue<double>.Mixed;
                    }
                }
                var defArr = ReadDoubleArray(defShown, n);
                var isScale = owner.Id == "icicle.Transform" && f.Key == "scale";
                VectorLockSpec? lockSpec = isScale
                    ? new VectorLockSpec(_scaleLock, () =>
                    {
                        _scaleLock = !_scaleLock;
                        if (_options.Preferences is { } prefs)
                            EditorAsync.Track(prefs.WriteSettingAsync("inspector", "scaleLock", JsonValue.Create(_scaleLock)), "inspector.save_scale_lock");
                        Invalidate();
                    })
                    : null;
                return _options.Fields.Vector(ctx, new VectorFieldSpec(
                    key, displayLabel, elemVals,
                    e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(
                        e.Phase, cur => DoubleArrayNode(e.Apply(ReadDoubleArray(cur, n) ?? new double[n])))), "inspector.edit_vector"),
                    f.Shape is VectorFieldShape v ? v.Spec : new NumberSpec(Unit: "°"),
                    defArr,
                    disabled,
                    lockSpec,
                    LabelTooltip: labelTooltip,
                    LabelVerbatim: labelVerbatim));
            }
            case ColorFieldShape:
            {
                FieldValue<UiColor> cval;
                if (!merged.IsMixed && !merged.HasElementMix && ReadDoubleArray(merged.Uniform, 4) is { } ca)
                    cval = FieldValue<UiColor>.Of(new UiColor(ca[0], ca[1], ca[2], ca[3]));
                else
                    cval = FieldValue<UiColor>.Mixed;
                UiColor? defColor = ReadDoubleArray(defShown, 4) is { } da
                    ? new UiColor(da[0], da[1], da[2], da[3])
                    : null;
                return _options.Fields.Color(ctx, new ColorFieldSpec(
                    key, displayLabel, cval,
                    e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(
                        e.Phase, cur =>
                        {
                            var arr = ReadDoubleArray(cur, 4) ?? [0, 0, 0, 1];
                            var next = e.Apply(new UiColor(arr[0], arr[1], arr[2], arr[3]));
                            return DoubleArrayNode([next.R, next.G, next.B, next.A]);
                        })), "inspector.edit_color"),
                    DefaultValue: defColor,
                    Disabled: disabled,
                    LabelTooltip: labelTooltip,
                    LabelVerbatim: labelVerbatim));
            }
            case EnumFieldShape en:
            {
                var val = merged.IsMixed || !JsonNodeHelpers.TryGetString(merged.Uniform, out var s)
                    ? FieldValue<string>.Mixed
                    : FieldValue<string>.Of(s);
                var def = JsonNodeHelpers.TryGetString(defShown, out var ds) ? ds : null;
                return _options.Fields.Dropdown(ctx, new DropdownFieldSpec(
                    key, displayLabel, val,
                    InspectorSchema.ValueOptions(owner.SchemaOwnerId, en.Options, ctx.Messages),
                    e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(
                        e.Phase, cur => JsonValue.Create(e.Apply(JsonNodeHelpers.TryGetString(cur, out var cs) ? cs : string.Empty)))), "inspector.edit_enum"),
                    def, disabled, labelTooltip, labelVerbatim));
            }
            case FlagsFieldShape flags:
                return _options.Fields.Flags(ctx, new FlagsFieldSpec(
                    key, displayLabel, [.. shownValues.Select(BitsOf)], InspectorSchema.FlagOptions(owner.SchemaOwnerId, flags, ctx.Messages),
                    e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(
                        e.Phase, cur => JsonValue.Create(e.Apply(BitsOf(cur))))), "inspector.edit_flags"),
                    defShown is null ? null : BitsOf(defShown), disabled, labelTooltip, labelVerbatim));
            case BoolFieldShape:
            {
                var val = merged.IsMixed || !JsonNodeHelpers.TryGetBool(merged.Uniform, out var b)
                    ? FieldValue<bool>.Mixed
                    : FieldValue<bool>.Of(b);
                var hasDef = JsonNodeHelpers.TryGetBool(defShown, out var db);
                return _options.Fields.Checkbox(ctx, new FieldSpec<bool>(
                    key, displayLabel, val,
                    e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(
                        e.Phase, cur => JsonValue.Create(e.Apply(JsonNodeHelpers.TryGetBool(cur, out var cb) && cb)))), "inspector.edit_bool"),
                    hasDef, db, disabled, labelTooltip, labelVerbatim));
            }
            case StringFieldShape or NamesFieldShape:
            {
                var val = merged.IsMixed || !JsonNodeHelpers.TryGetString(merged.Uniform, out var s)
                    ? FieldValue<string>.Mixed
                    : FieldValue<string>.Of(s);
                var def = JsonNodeHelpers.TryGetString(defShown, out var ds) ? ds : null;
                return _options.Fields.Text(ctx, new TextFieldSpec(
                    key, displayLabel, val,
                    e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(
                        e.Phase, cur => JsonValue.Create(e.Apply(JsonNodeHelpers.TryGetString(cur, out var cs) ? cs : string.Empty)))), "inspector.edit_string"),
                    DefaultValue: def, Disabled: disabled, LabelTooltip: labelTooltip, LabelVerbatim: labelVerbatim));
            }
            case AssetFieldShape af:
            {
                var isMixed = merged.IsMixed || merged.HasElementMix;
                var refStr = !isMixed && JsonNodeHelpers.TryGetString(merged.Uniform, out var rs) && rs.Length > 0 ? rs : null;
                var detailed = refStr is not null ? _options.Assets.ShownDetailed(refStr) : null;
                var thumbImg = detailed is { Path: { } file, Missing: false } ? _thumbnails.Get(af.AssetKind, file)?.ToImageSource() : null;
                return _options.Fields.Asset(ctx, new AssetFieldSpec(
                    Key: key,
                    Label: displayLabel,
                    Value: isMixed ? FieldValue<string?>.Mixed : FieldValue<string?>.Of(refStr),
                    AssetKind: af.AssetKind,
                    Look: _options.Assets.LookOf(af.AssetKind, ctx.Tokens),
                    Asset: detailed?.ToSummary(),
                    OnPick: anchor => EditorAsync.Track(PickAssetAsync(bound, af.AssetKind, refStr, anchor), "inspector.pick_asset"),
                    OnEdit: e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(
                        e.Phase, cur =>
                        {
                            var prev = JsonNodeHelpers.TryGetString(cur, out var ps) ? ps : null;
                            var nxt = e.Apply(prev);
                            return nxt is null ? null : JsonValue.Create(nxt);
                        })), "inspector.edit_asset"),
                    Thumbnail: thumbImg,
                    DefaultValue: null,
                    HasDefault: owner.Kind != OwnerKind.Cutscene,
                    Disabled: disabled,
                    LabelTooltip: labelTooltip,
                    LabelVerbatim: labelVerbatim,
                    Play: af.AssetKind == SoundKind && refStr is not null ? new AssetPlay(_sound.Plays(refStr), () => _sound.Toggle(refStr)) : null,
                    Required: owner.Kind == OwnerKind.Cutscene));
            }
            case EntityFieldShape:
            {
                // By the name that the Hierarchy shows.
                string? Named(JsonNode? value) => ValueCodec.TryDecodeEntityId(value, out var entity) && !entity.IsNone
                    ? _options.World().LastIndex?.IdOf(entity.Raw) ?? SelectionIds.ForEntity(entity.Raw, null)
                    : null;
                JsonNode? Of(string? id) => id is null ? null
                    : _options.World().LastIndex?.EntityOf(id) is { } entity ? ValueCodec.EncodeEntityId(new Entity(entity))
                    : throw IcicleError.InvalidParams(f.Key, $"names no Entity: \"{id}\"");
                return ByName(() => _options.World().LastIndex?.Selectable ?? [], static m => m.Get(I18nKeys.InspectorNone), Named, Of, hasDefault: true);
            }
            case NameFieldShape name:
                return ByName(
                    () => _options.Cutscenes!.Names(name.Component), name.Nobody, static value => JsonNodeHelpers.TryGetString(value, out var who) ? who : null,
                    who => who is null ? null : JsonValue.Create(_options.Cutscenes!.NameOf(who)), hasDefault: false);
            case GroupFieldShape grp:
                return BuildGroupNode(ctx, f, displayLabel, localized, labelTooltip, grp.Fields, owner, path, readOnly);
            default:
                return _options.Fields.Text(ctx, new TextFieldSpec(
                    key, displayLabel,
                    merged.IsMixed || merged.HasElementMix
                        ? FieldValue<string>.Mixed
                        : FieldValue<string>.Of(_options.Assets.Named(FormatDisplayText(merged.Uniform))),
                    static _ => { },
                    Disabled: ctx.Messages.Get(I18nKeys.InspectorNotEditable),
                    LabelTooltip: labelTooltip,
                    LabelVerbatim: labelVerbatim));
        }

        // An Entity, picked from a list or dropped from the Hierarchy.
        UiNode ByName(Func<IReadOnlyList<string>> names, Func<MessageCatalog, string>? nobody, Func<JsonNode?, string?> decode, Func<string?, JsonNode?> encode, bool hasDefault)
        {
            var current = merged.IsMixed ? null : decode(merged.Uniform);
            return _options.Fields.EntityRef(ctx, new EntityFieldSpec(
                key, displayLabel, merged.IsMixed ? FieldValue<string?>.Mixed : FieldValue<string?>.Of(current),
                OnPick: anchor => EditorAsync.Track(PickNameAsync(bound, names(), current, nobody, encode, anchor), "inspector.pick_entity"),
                OnEdit: e => EditorAsync.Track(EditJsonAsync(bound, f.Shape, new FieldEdit<JsonNode?>(e.Phase, cur => encode(e.Apply(decode(cur))))), "inspector.edit_entity"),
                HasDefault: hasDefault, Disabled: disabled, LabelTooltip: labelTooltip, LabelVerbatim: labelVerbatim, Nobody: nobody?.Invoke(ctx.Messages)));
        }
    }

    private static long BitsOf(JsonNode? value) => JsonNodeHelpers.TryGetInt64(value, out var bits) ? bits : 0L;

    private UiNode BuildGroupNode(
        BuildContext ctx,
        SchemaField f,
        string displayLabel,
        bool localized,
        UiTooltip labelTooltip,
        IReadOnlyList<SchemaField> items,
        FieldOwner owner,
        string[] path,
        bool readOnly)
    {
        var t = ctx.Tokens;
        var key = $"{owner.Id}/{string.Join('/', path)}";
        var open = _openGroups.Contains(key);
        var kids = new List<UiNode>(2)
        {
            new()
            {
                Key = "head",
                Role = UiRole.Button,
                Name = displayLabel,
                Tooltip = labelTooltip,
                States = new UiStates { Expanded = open },
                Style = new UiStyle
                {
                    Height = t.Size.FieldRow,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 4.0,
                    Color = t.Color.Text.Secondary,
                },
                Variants = new UiVariants { Hover = new UiPaintStyle { Color = t.Color.Text.Primary } },
                OnClick = _ =>
                {
                    if (!_openGroups.Remove(key)) _openGroups.Add(key);
                    Invalidate();
                },
                Children =
                [
                    EditorControls.IconNode("chevron", open ? IconName.ChevronDown : IconName.ChevronRight, t.Size.IconSm,
                        new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Tertiary }),
                    new UiNode
                    {
                        Key = "label",
                        Text = new UiText(displayLabel, EditorControls.TextStyleOf(t.Type.Body), Verbatim: !localized),
                    },
                ],
            },
        };
        if (open)
        {
            kids.Add(new UiNode
            {
                Key = "items",
                Style = new UiStyle { FlexDirection = FlexDirection.Column, Padding = new Edges(0.0, 0.0, 0.0, t.Size.Indent) },
                Children = _options.Fields.Nested(t.Size.Indent, () => items.Select(it => BuildFieldNode(ctx, it, owner, [.. path, it.Key], readOnly)).ToArray()),
            });
        }
        return new UiNode { Key = key, Style = new UiStyle { FlexDirection = FlexDirection.Column }, Children = kids };
    }

    private async Task PickAssetAsync(BoundField bound, string kind, string? current, string anchor)
    {
        var ctx = Context();
        if (ctx is null) return;
        var (picked, value) = await _options.Assets.PickAsync(ctx, kind, current, anchor);
        if (!picked) return;
        await EditJsonAsync(bound, new AssetFieldShape(kind), new FieldEdit<JsonNode?>(
            FieldPhase.Set, _ => value is null ? null : JsonValue.Create(value)));
    }

    private IReadOnlyList<MenuEntry> BuildCardMenu(string component, bool isComponentOverridden, bool hasInstanceOverrides)
    {
        var args = new JsonObject { ["component"] = component };
        var canPaste = _copied is not null && string.Equals(_copied.Component, component, StringComparison.Ordinal);
        var entries = new List<MenuEntry>
        {
            new MenuCommand("inspector.reset-component", (JsonObject)args.DeepClone()),
            new MenuCommand("inspector.copy-component", (JsonObject)args.DeepClone()),
            new MenuCommand(
                "inspector.paste-component-values",
                (JsonObject)args.DeepClone(),
                DisabledReason: canPaste ? null : static m => m.Get(I18nKeys.InspectorNoCopiedValues)),
        };

        if (component == "icicle.AnimationPlayer")
        {
            entries.Add(MenuEntry.Separator);
            entries.Add(new MenuCommand("entity.build-ragdoll"));
        }

        if (isComponentOverridden)
        {
            entries.Add(MenuEntry.Separator);
            entries.Add(new MenuCommand("inspector.revert-override", (JsonObject)args.DeepClone()));
            entries.Add(new MenuCommand("inspector.apply-overrides-to-source", (JsonObject)args.DeepClone()));
            entries.Add(new MenuCommand("inspector.revert-all-overrides"));
        }
        else if (hasInstanceOverrides && string.Equals(component, SceneInstanceComponent, StringComparison.Ordinal))
        {
            entries.Add(MenuEntry.Separator);
            entries.Add(new MenuCommand("inspector.apply-overrides-to-source"));
            entries.Add(new MenuCommand("inspector.revert-all-overrides"));
        }

        entries.Add(MenuEntry.Separator);
        entries.Add(new MenuCommand("inspector.remove-component", (JsonObject)args.DeepClone()));
        return entries;
    }

    private UiNode BuildSceneOverridesActions(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        return new UiNode
        {
            Key = "scene-overrides-actions",
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 6.0,
                Padding = new Edges(4.0, t.Size.Pad.Panel, 4.0, t.Size.Pad.Panel),
            },
            Children =
            [
                EditorControls.Button(t, new ButtonSpec(
                    Key: "apply-to-source",
                    Label: msg.Get(I18nKeys.CommandsInspectorApplyOverridesToSource),
                    OnClick: _ => EditorAsync.Track(
                        _registry?.RunAsync("inspector.apply-overrides-to-source", null, CommandSource.Button, interactive: false),
                        "cmd:inspector.apply-overrides-to-source"),
                    Variant: ButtonVariant.Secondary,
                    Icon: IconName.Save,
                    Tooltip: ctx.CommandTooltip("inspector.apply-overrides-to-source"))),
                EditorControls.Button(t, new ButtonSpec(
                    Key: "revert-all",
                    Label: msg.Get(I18nKeys.CommandsInspectorRevertAllOverrides),
                    OnClick: _ => EditorAsync.Track(
                        _registry?.RunAsync("inspector.revert-all-overrides", null, CommandSource.Button, interactive: false),
                        "cmd:inspector.revert-all-overrides"),
                    Variant: ButtonVariant.Secondary,
                    Icon: IconName.Reset,
                    Tooltip: ctx.CommandTooltip("inspector.revert-all-overrides"))),
            ],
        };
    }

    private UiNode BuildCard(
        BuildContext ctx,
        string id,
        string title,
        IconName glyph,
        Func<IReadOnlyList<UiNode>> body,
        IReadOnlyList<MenuEntry>? menu,
        string? accessibleName = null,
        UiTooltip? tooltip = null,
        bool highlighted = false,
        bool titleVerbatim = true)
    {
        var t = ctx.Tokens;
        var open = !_collapsed.Contains(id);
        var headKids = new List<UiNode>(2)
        {
            new()
            {
                Key = "toggle",
                Role = UiRole.Button,
                Name = accessibleName ?? title,
                Tooltip = tooltip,
                States = new UiStates { Expanded = open },
                Style = new UiStyle
                {
                    FlexGrow = 1.0,
                    MinWidth = 0.0,
                    Height = DimensionValue.Percent(100),
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 4.0,
                },
                OnClick = e =>
                {
                    if (!_collapsed.Remove(id)) _collapsed.Add(id);
                    if (_options.Preferences is { } prefs)
                        EditorAsync.Track(prefs.WriteSettingAsync("inspector", "collapsed", JsonUtil.StringArray(_collapsed)), "inspector.save_collapsed");
                    Invalidate();
                },
                Children =
                [
                    EditorControls.IconNode("chevron", open ? IconName.ChevronDown : IconName.ChevronRight, t.Size.IconSm,
                        new UiStyle { Width = 16.0, FlexShrink = 0.0, Color = t.Color.Text.Tertiary }),
                    EditorControls.IconNode("icon", glyph, t.Size.Icon,
                        new UiStyle { FlexShrink = 0.0, Margin = new Edges(0.0, 4.0, 0.0, 0.0), Color = highlighted ? t.Color.Accent.Base : t.Color.Text.Secondary }),
                    new UiNode
                    {
                        Key = "title",
                        Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0, Color = t.Color.Text.Primary },
                        Text = new UiText(title, EditorControls.TextStyleOf(t.Type.BodyStrong), Verbatim: titleVerbatim),
                    },
                ],
            },
        };

        if (menu is not null)
        {
            var handlers = _options.Menus.Button(() => menu);
            headKids.Add(EditorControls.IconButton(t, new IconButtonSpec(
                Key: "more",
                Icon: IconName.More,
                Tooltip: new UiTooltip(ctx.Messages.Get(I18nKeys.InspectorComponentActions)),
                Size: t.Size.ControlSm,
                OnClick: handlers.OnClick,
                OnPointerDown: handlers.OnPointerDown,
                OnPointerMove: handlers.OnPointerMove,
                OnPointerUp: handlers.OnPointerUp)));
        }

        var children = new List<UiNode>
        {
            new()
            {
                Key = "head",
                Style = new UiStyle
                {
                    Height = t.Size.FieldRow,
                    Margin = new Edges(8.0, 8.0, 4.0, 8.0),
                    Radius = t.Radius.Sm,
                    Background = t.Color.Surface.Raised,
                    Border = highlighted ? new UiBorder(t.Stroke.Hairline, t.Color.Accent.Base) : null,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 4.0,
                    Padding = new Edges(0.0, 0.0, 0.0, 4.0),
                },
                OnRightClick = menu is not null ? e => _options.Menus.Context(menu, e.X, e.Y, e.Keyboard) : null,
                Children = headKids,
            },
        };
        if (open) children.Add(Body(body()));
        return new UiNode
        {
            Key = $"card-{id}",
            Style = new UiStyle { FlexDirection = FlexDirection.Column },
            Children = children,
        };
    }

    private UiNode BuildEntityHeader(BuildContext ctx, Selection<string> sel)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var ids = sel.Ids;
        var single = ids.Length == 1 ? ids[0] : null;
        var primary = sel.Active ?? (ids.Length > 0 ? ids[0] : string.Empty);
        var firstComps = _data.TryGetValue(primary, out var fm) ? (IReadOnlyCollection<string>)fm.Keys : [];
        var hasVis = _componentSchemas?.ContainsKey(VisibilityComponent) == true;
        var visStates = ids.Select(id =>
        {
            var hidden = _data.TryGetValue(id, out var m) &&
                         m.TryGetValue(VisibilityComponent, out var vn) &&
                         vn is JsonObject vo &&
                         JsonNodeHelpers.TryGetString(vo["mode"], out var mode) &&
                         mode == "hidden";
            return (JsonNode?)JsonValue.Create(hidden);
        }).ToList();
        var mergedHidden = InspectorSchema.Merge(visStates);
        var allHidden = !mergedHidden.IsMixed && JsonNodeHelpers.TryGetBool(mergedHidden.Uniform, out var hb) && hb;

        var kids = new List<UiNode>(3)
        {
            EditorControls.IconNode("icon", Icons.EntityIcon(firstComps), t.Size.Icon,
                new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Secondary }),
            single is not null
                ? new UiNode
                {
                    Key = "name",
                    Role = UiRole.Textbox,
                    Name = msg.Get(I18nKeys.InspectorName),
                    TextInput = new UiTextInput
                    {
                        Value = _renaming is { } now && string.Equals(now.From, single, StringComparison.Ordinal) ? now.To : single,
                        Style = EditorControls.TextStyleOf(t.Type.Body),
                        SelectionColor = t.Color.Selection.Focused,
                        OnCommit = text =>
                        {
                            EditorAsync.Track(RenameEntityAsync(single, text), "inspector.rename");
                            return true;
                        },
                    },
                    Style = new UiStyle
                    {
                        FlexGrow = 1.0,
                        MinWidth = 0.0,
                        Height = t.Size.Control,
                        Padding = Edges.Symmetric(0.0, 8.0),
                        Radius = t.Radius.Sm,
                        Background = t.Color.Surface.Input,
                        Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                        Color = t.Color.Text.Primary,
                    },
                    Variants = new UiVariants
                    {
                        Hover = new UiPaintStyle { Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Strong) },
                        FocusVisible = EditorControls.FocusRing(t),
                    },
                }
                : new UiNode
                {
                    Key = "count",
                    Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0, Color = t.Color.Text.Secondary, Padding = Edges.Symmetric(0.0, 8.0) },
                    Text = new UiText(msg.Format(I18nKeys.InspectorSelected, ("count", ids.Length)), EditorControls.TextStyleOf(t.Type.Body)),
                },
        };

        if (hasVis)
        {
            var btn = EditorControls.IconButton(t, new IconButtonSpec(
                Key: "visibility",
                Icon: allHidden ? IconName.Hidden : IconName.Visible,
                Tooltip: new UiTooltip(msg.Get(I18nKeys.InspectorVisibility)),
                Color: allHidden ? t.Color.Text.Tertiary : null,
                OnClick: e =>
                {
                    var app = _options.World();
                    var mode = allHidden ? "inherited" : "hidden";
                    UndoLabel lbl = m => m.Format(I18nKeys.InspectorChange, ("field", m.Get(I18nKeys.InspectorVisibility)));
                    var ops = new JsonArray();
                    foreach (var id in ids)
                    {
                        ops.Add((JsonNode)new JsonObject
                        {
                            ["op"] = "insert",
                            ["entity"] = id,
                            ["components"] = new JsonObject { [VisibilityComponent] = new JsonObject { ["mode"] = mode } },
                        });
                    }
                    EditorAsync.Track(app.Undo.GroupAsync(lbl, async group =>
                    {
                        _writes++;
                        try { await SendOpsAsync(app, ops, group); }
                        catch (Exception ex) { Context()?.Toast(EditorToast.Failed(lbl.Invoke, ex.Message)); }
                        _stale = true;
                    }), "inspector.toggle_visibility");
                }));
            kids.Add(btn with
            {
                States = new UiStates
                {
                    Checked = mergedHidden.IsMixed
                        ? UiCheckedState.Mixed
                        : allHidden ? UiCheckedState.Unchecked : UiCheckedState.Checked,
                },
            });
        }

        return new UiNode
        {
            Key = "inspector-head",
            Style = new UiStyle
            {
                FlexShrink = 0.0,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 8.0,
                Padding = new Edges(4.0, 8.0, 8.0, 12.0),
            },
            Children = kids,
        };
    }

    private async Task RenameEntityAsync(string from, string to)
    {
        if (_registry is null) return;
        var world = _options.World();
        _renaming = (from, to);
        Invalidate();
        var outcome = await _registry.RunAsync(
            "entity.rename",
            new JsonObject { ["entity"] = from, ["name"] = to },
            CommandSource.Button,
            interactive: false);
        _renaming = null;
        Invalidate();
        if (!outcome.Ok) return;
        _writes++;
        if (ReferenceEquals(world, _options.World()) && _data.TryGetValue(from, out var was)) _data[to] = was;
        Renamed(world, s => SelectionOps.WithRenamed(s, id => string.Equals(id, from, StringComparison.Ordinal) ? to : id, StringComparer.Ordinal));
        _stale = true;
        Invalidate();
    }

    private UiNode BuildSceneHeader(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var scene = _options.SceneName?.Invoke(msg);
        return new UiNode
        {
            Key = "inspector-head",
            Style = new UiStyle { FlexShrink = 0.0, FlexDirection = FlexDirection.Column, Gap = 2.0, Padding = new Edges(4.0, 12.0, 8.0, 12.0) },
            Children =
            [
                new UiNode
                {
                    Key = "title",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 8.0, Color = t.Color.Text.Primary },
                    Children =
                    [
                        EditorControls.IconNode("icon", IconName.Scene, t.Size.Icon, new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Secondary }),
                        new UiNode
                        {
                            Key = "name",
                            Style = new UiStyle { MinWidth = 0.0 },
                            Text = new UiText(scene ?? msg.Get(I18nKeys.InspectorScene), EditorControls.TextStyleOf(t.Type.BodyStrong), Verbatim: scene is not null),
                        },
                    ],
                },
                Caption(ctx, "hint", msg.Get(I18nKeys.InspectorNoSelection)),
            ],
        };
    }

    private (string Name, UiTooltip Tooltip) AssetLabelAndTooltip(BuildContext ctx, string path)
    {
        var name = _options.Assets.NameOf(path);
        var type = _options.Assets.KindLookOf(_options.Assets.KindOf(path)).Label(ctx.Messages);
        var data = new List<string>(2) { path };
        if (_options.Assets.IdOf(path) is { } id) data.Add(id);
        return (
            ctx.Messages.Format(I18nKeys.AssetsTyped, ("name", name), ("type", type)),
            new UiTooltip(name, Description: type, Data: data));
    }

    private UiNode BuildAssetHeader(BuildContext ctx, string path)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var kind = _options.Assets.KindOf(path);
        var look = _options.Assets.KindLookOf(kind);
        var name = _options.Assets.NameOf(path);
        var id = _options.Assets.IdOf(path);
        var (aname, atip) = AssetLabelAndTooltip(ctx, path);

        var typeKids = new List<UiNode>(2) { Caption(ctx, "type", _options.Assets.WhereOf(msg, kind, path)) };
        if (MaterialFiles.IsMaterialFile(path))
        {
            var docState = _materials.At(path).State;
            var stateKey = docState switch
            {
                AssetDocumentState.Previewing => "previewing",
                AssetDocumentState.Failed => "notSaved",
                _ => "saved",
            };
            typeKids.Add(Caption(ctx, "saved", msg.Get("inspector", stateKey)));
        }

        var kids = new List<UiNode>(3)
        {
            new()
            {
                Key = "title",
                Name = aname,
                Tooltip = atip,
                Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 8.0 },
                Children =
                [
                    new UiNode
                    {
                        Key = "stripe",
                        Style = new UiStyle
                        {
                            Width = 3.0,
                            Height = t.Size.Icon,
                            FlexShrink = 0.0,
                            Radius = t.Radius.Xs,
                            Background = AssetLooks.ColorOf(look.Hue, t),
                        },
                    },
                    EditorControls.IconNode("icon", look.Icon, t.Size.Icon, new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Secondary }),
                    new UiNode
                    {
                        Key = "name",
                        Style = new UiStyle { MinWidth = 0.0, Color = t.Color.Text.Primary },
                        Text = new UiText(name, EditorControls.TextStyleOf(t.Type.BodyStrong), Verbatim: true, MaxLines: 1, Overflow: TextOverflow.EllipsisMiddle),
                    },
                ],
            },
            new()
            {
                Key = "type",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = 6.0 },
                Children = typeKids,
            },
        };

        if (id is not null)
        {
            kids.Add(new UiNode
            {
                Key = "id",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 6.0 },
                Children =
                [
                    Caption(ctx, "label", msg.Get(I18nKeys.InspectorId)),
                    Caption(ctx, "id", id, verbatim: true) with { Style = new UiStyle { Color = t.Color.Text.Secondary, MinWidth = 0.0 } },
                    EditorControls.IconButton(t, new IconButtonSpec(
                        Key: "copy-id",
                        Icon: IconName.Copy,
                        Tooltip: ctx.CommandTooltip("assets.copy-id"),
                        Color: t.Color.Text.Tertiary,
                        Size: t.Size.ControlSm,
                        Glyph: t.Size.IconXs,
                        OnClick: e => EditorAsync.Track(_registry?.RunAsync(
                            "assets.copy-id",
                            new JsonObject { ["ref"] = _options.Assets.RefOf(kind, path) },
                            CommandSource.Button,
                            interactive: false), "cmd:assets.copy-id"))),
                ],
            });
        }

        return new UiNode
        {
            Key = "inspector-head",
            Style = new UiStyle { FlexShrink = 0.0, FlexDirection = FlexDirection.Column, Gap = 2.0, Padding = new Edges(4.0, 12.0, 8.0, 12.0) },
            Children = kids,
        };
    }

    private UiNode BuildMaterialPreview(BuildContext ctx, string path)
    {
        var t = ctx.Tokens;
        var drawn = _materials.Thumbnail(path);
        return new UiNode
        {
            Key = "material-preview",
            Style = new UiStyle
            {
                FlexShrink = 0.0,
                Height = MaterialFiles.PreviewSize + 16.0,
                Margin = Edges.Symmetric(4.0, 0.0),
                Radius = t.Radius.Md,
                Background = t.Color.Surface.App,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
            },
            Children = drawn is not null
                ?
                [
                    new UiNode
                    {
                        Key = "image",
                        Role = UiRole.Image,
                        Name = ctx.Messages.Get(I18nKeys.InspectorPreview),
                        Image = new UiImage(drawn.ToImageSource()),
                        Style = new UiStyle { Width = MaterialFiles.PreviewSize, Height = MaterialFiles.PreviewSize },
                    },
                ]
                : [],
        };
    }

    private IReadOnlyList<UiNode> BuildMaterialBody(BuildContext ctx, string path)
    {
        var docEntry = _materials.At(path);
        var doc = docEntry.Doc;
        if (doc is null)
            return docEntry.Error is null ? [] : [Row(Caption(ctx, "material-error", docEntry.Error, verbatim: true))];

        var models = _materials.Models;
        static string ShortModel(string id)
        {
            var at = id.IndexOf('@', StringComparison.Ordinal);
            return at >= 0 ? id[..at] : id;
        }
        var docModel = JsonNodeHelpers.TryGetString(doc["shadingModel"], out var sm) ? sm : string.Empty;
        var model = models.FirstOrDefault(m => string.Equals(ShortModel(m.Id), ShortModel(docModel), StringComparison.Ordinal));
        var current = model?.Id ?? docModel;
        var props = model?.Schema["properties"] as JsonObject;
        var owner = new FieldOwner(OwnerKind.Material, path, [], SchemaId: ShortModel(current));
        UndoLabel lbl = m => m.Format(I18nKeys.InspectorChange, ("field", m.Get(I18nKeys.InspectorShadingModel)));

        var list = new List<UiNode>
        {
            BuildMaterialPreview(ctx, path),
            _options.Fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: $"{path}/shadingModel",
                Label: ctx.Messages.Get(I18nKeys.InspectorShadingModel),
                Value: current,
                Options: models.Select(m => new DropdownOption(m.Id, ShortModel(m.Id))).ToArray(),
                OnEdit: e =>
                {
                    if (e.Phase == FieldPhase.Cancel || !docEntry.HasFile || docEntry.File is null) return;
                    var chosen = e.Apply(current);
                    var picked = models.FirstOrDefault(m => string.Equals(m.Id, chosen, StringComparison.Ordinal));
                    if (picked is null || string.Equals(picked.Id, current, StringComparison.Ordinal)) return;
                    EditorAsync.Track(_options.Main.Undo.GroupAsync(lbl, group =>
                        docEntry.CommitAsync(MaterialFiles.WithShadingModel(docEntry.File, picked), group)), "inspector.shading_model");
                })),
        };

        if (props?["params"] is JsonObject paramsSchema)
        {
            foreach (var f in InspectorSchema.FieldsOf(paramsSchema))
            {
                // A 0 or 1 of a Material is one of two UV sets, not something that is on or off.
                var shown = f.Shape is BoolFieldShape { Number: true } ? f with { Shape = new NumberFieldShape(new NumberSpec(Integer: true, Min: 0.0, Max: 1.0)) } : f;
                list.Add(BuildFieldNode(ctx, shown, owner, ["params", f.Key], readOnly: false));
            }
        }

        var extraProps = new JsonObject();
        if (props?["renderState"] is JsonObject rs) extraProps["renderState"] = rs.DeepClone();
        if (props?["switches"] is JsonObject sw) extraProps["switches"] = sw.DeepClone();
        foreach (var sec in InspectorSchema.FieldsOf(new JsonObject { ["properties"] = extraProps }))
        {
            if (sec.Shape is GroupFieldShape { Fields.Length: > 0 })
                list.Add(BuildFieldNode(ctx, sec, owner, [sec.Key], readOnly: false));
        }
        return list;
    }

    /// <summary>What the App knows of a file; null until it answered.</summary>
    private JsonNode? FactsOf(string reference, object of)
    {
        if (!Equals(_facts.Of, of))
        {
            _facts = (of, null);
            EditorAsync.Track(ReadFactsAsync(reference, of), "inspector.asset_facts");
        }
        return _facts.Details;
    }

    private async Task ReadFactsAsync(string reference, object of)
    {
        JsonNode? info;
        try
        {
            info = await _options.Main.CallAsync("asset.info", new JsonObject { ["ref"] = reference });
        }
        catch
        {
            // The next build asks again.
            if (Equals(_facts.Of, of)) _facts = default;
            throw;
        }
        if (!Equals(_facts.Of, of)) return;
        _facts.Details = info?["details"];
        Invalidate();
    }

    private UiNode BuildSound(BuildContext ctx, string path)
    {
        var msg = ctx.Messages;
        var clip = $"{SoundKind}:{path}";
        var plays = _sound.Plays(clip);
        var facts = FactsOf(clip, path) is not { } details ? null : string.Join(" · ",
            ctx.Formatters.Clock(details["duration"]!.GetValue<double>()),
            string.Create(CultureInfo.InvariantCulture, $"{details["sampleRate"]!.GetValue<int>() / 1000.0:0.###} kHz"),
            details["channels"]!.GetValue<int>() switch { 1 => msg.Get(I18nKeys.InspectorMono), 2 => msg.Get(I18nKeys.InspectorStereo), var many => $"{many} ch" });
        return new UiNode
        {
            Key = "sound",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 8.0, Margin = Edges.Symmetric(4.0, 0.0) },
            Children =
            [
                EditorControls.Button(ctx.Tokens, new ButtonSpec(
                    plays ? "stop" : "play", msg.Get(plays ? I18nKeys.InspectorStopSound : I18nKeys.InspectorPlaySound),
                    _ => _sound.Toggle(clip), Icon: plays ? IconName.Stop : IconName.Play)),
                .. facts is null ? [] : new[] { Caption(ctx, "facts", facts, verbatim: true) },
            ],
        };
    }

    private UiNode BuildAssetView(BuildContext ctx, string path)
    {
        IReadOnlyList<UiNode> children = [];
        IReadOnlyList<UiNode>? cards = null;
        var kind = _options.Assets.KindOf(path);
        var isTexture = AssetId.EndsIn(path, ".png") || string.Equals(kind, "icicle.texture", StringComparison.Ordinal);
        var isEnvMap = AssetId.EndsIn(path, ".hdr") || AssetId.EndsIn(path, ".exr") || string.Equals(kind, "icicle.envMap", StringComparison.Ordinal);
        if (MaterialFiles.IsMaterialFile(path))
        {
            children = BuildMaterialBody(ctx, path);
        }
        else if (AssetId.EndsIn(path, AssetSuffixes.TileMap))
        {
            children = BuildTileMap(ctx, path);
        }
        else if (AssetId.EndsIn(path, AssetSuffixes.Terrain))
        {
            children = [.. BuildTerrain(ctx, path), Row(Caption(ctx, "terrain-paint", ctx.Messages.Get(I18nKeys.InspectorTerrainPaintIt)))];
        }
        else if (AssetId.EndsIn(path, AssetSuffixes.Plants))
        {
            children = BuildPlants(ctx, path);
        }
        else if (AssetId.EndsIn(path, AssetSuffixes.Logic))
        {
            children = BuildLogic(ctx, path);
        }
        else if (AssetId.EndsIn(path, AssetSuffixes.StateTree))
        {
            cards = BuildStateTree(ctx, path);
        }
        else if (AssetId.EndsIn(path, AssetSuffixes.Cutscene) && _options.Cutscenes is not null)
        {
            cards = [.. BuildCutscene(ctx, path)];
        }
        else if (isTexture || isEnvMap)
        {
            var shownKind = isEnvMap ? "icicle.envMap" : "icicle.texture";
            var thumb = _thumbnails.Get(shownKind, path);
            var list = new List<UiNode>(2);
            if (thumb is not null)
            {
                list.Add(new UiNode
                {
                    Key = "texture-preview",
                    Style = new UiStyle
                    {
                        FlexShrink = 0.0,
                        Height = MaterialFiles.PreviewSize + 16.0,
                        Margin = Edges.Symmetric(4.0, 0.0),
                        Radius = ctx.Tokens.Radius.Md,
                        Background = ctx.Tokens.Color.Surface.App,
                        AlignItems = AlignItems.Center,
                        JustifyContent = JustifyContent.Center,
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "image",
                            Role = UiRole.Image,
                            Name = ctx.Messages.Get(I18nKeys.InspectorPreview),
                            Image = new UiImage(thumb.ToImageSource(), Fit: UiImageFit.Contain),
                            Style = new UiStyle { Width = MaterialFiles.PreviewSize, Height = MaterialFiles.PreviewSize },
                        },
                    ],
                });
                // The picture is a small one, so its size says nothing about the Texture.
                if (FactsOf($"{shownKind}:{path}", thumb) is { } details)
                    list.Add(Row(Caption(ctx, "texture-size", $"{details["width"]} × {details["height"]}", verbatim: true)));
            }
            else
            {
                list.Add(Row(Caption(ctx, "nothing", ctx.Messages.Get(I18nKeys.InspectorNothingToEdit))));
            }
            children = list;
        }
        else if (kind == SoundKind)
        {
            children = [BuildSound(ctx, path)];
        }
        else
        {
            children = [Row(Caption(ctx, "nothing", ctx.Messages.Get(I18nKeys.InspectorNothingToEdit)))];
        }

        return new UiNode
        {
            Key = $"asset-{path}",
            Style = new UiStyle { FlexDirection = FlexDirection.Column, Padding = new Edges(0.0, 0.0, 8.0, 0.0) },
            Children = cards ?? [Body(children)],
        };
    }

    private UiNode BuildAddComponentButton(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var b = t.Component.Button;
        var label = ctx.Messages.Get(I18nKeys.CommonAddComponent);
        return new UiNode
        {
            Key = "add-component",
            Style = new UiStyle { FlexDirection = FlexDirection.Column, Padding = Edges.Symmetric(12.0, 8.0) },
            Children =
            [
                new UiNode
                {
                    Key = "button",
                    Role = UiRole.Button,
                    Name = label,
                    Tooltip = ctx.CommandTooltip("inspector.add-component"),
                    Style = new UiStyle
                    {
                        Height = t.Size.Control,
                        Padding = Edges.Symmetric(0.0, 12.0),
                        Radius = t.Radius.Sm,
                        Background = b.Fill,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        JustifyContent = JustifyContent.Center,
                        Gap = 6.0,
                        Color = t.Color.Text.Primary,
                    },
                    Variants = new UiVariants
                    {
                        Hover = new UiPaintStyle { Background = b.Hover },
                        Press = new UiPaintStyle { Background = b.Press },
                    },
                    OnClick = e =>
                    {
                        _addFromNodeId = e.NodeId;
                        EditorAsync.Track(_registry?.RunAsync("inspector.add-component", null, CommandSource.Button, interactive: true), "cmd:inspector.add-component");
                    },
                    Children =
                    [
                        EditorControls.IconNode("icon", IconName.Add, t.Size.Icon, new UiStyle { Color = t.Color.Text.Secondary }),
                        new UiNode { Key = "label", Text = new UiText(label, EditorControls.TextStyleOf(t.Type.BodyStrong)) },
                    ],
                },
            ],
        };
    }

    private (BoundField Bound, FieldShape Shape)? ResolveField(JsonNode? args)
    {
        var explicitField = args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["field"], out var f) ? f : null;
        string? key = explicitField;
        if (key is null)
        {
            var focused = _options.Surface()?.State.FocusedId ?? string.Empty;
            key = _shownFields.Keys
                .Where(k => focused.Contains($"/{k}/", StringComparison.Ordinal))
                .OrderByDescending(static k => k.Length)
                .FirstOrDefault();
        }
        if (key is not null && _shownFields.TryGetValue(key, out var found))
            return found;
        if (explicitField is not null)
            throw new InvalidOperationException($"The Inspector shows no field \"{explicitField}\".");
        return null;
    }

    private JsonNode? ReadUniformDisplayValue(BoundField bound, FieldShape shape)
    {
        var values = OwnerIds(bound.Owner)
            .Select(id => ToDisplay(shape, ValueAt(bound.Owner, bound.Path, bound.Default, id)))
            .ToList();
        var merged = InspectorSchema.Merge(values);
        if (merged.IsMixed || (merged.HasElementMix && merged.Elements.Any(static e => e.IsMixed)))
            throw new InvalidOperationException($"{bound.Label} differs across the selected Entities.");
        return merged.Uniform;
    }

    private JsonObject CopyWithReceipt(CommandContext ctx, BoundField bound, string text)
    {
        _options.Surface()?.Copy(text);
        ctx.Status(m => m.Format(
            I18nKeys.InspectorCopied,
            ("name", InspectorSchema.FieldLabel(bound.Owner.SchemaOwnerId, bound.Field, m, out _))));
        return new JsonObject { ["text"] = text };
    }

    private static string FormatDisplayText(JsonNode? value)
    {
        static string FormatOne(JsonNode? n)
        {
            if (n is null) return string.Empty;
            if (JsonNodeHelpers.TryGetString(n, out var s)) return s;
            if (JsonNodeHelpers.TryGetBool(n, out var b)) return b ? "true" : "false";
            if (JsonNodeHelpers.TryGetInt64(n, out var whole)) return whole.ToString(CultureInfo.InvariantCulture);
            if (JsonNodeHelpers.TryGetDouble(n, out var d)) return d.ToString("G7", CultureInfo.InvariantCulture);
            return JsonUtil.ToCompactJson(n);
        }
        if (value is JsonArray arr)
            return string.Join(", ", arr.Select(FormatOne));
        return FormatOne(value);
    }

    private async Task<JsonNode?> ParseFieldTextAsync(FieldShape shape, string label, string raw)
    {
        var t = raw.Trim();
        Exception Fail(string why) => new InvalidOperationException($"\"{t}\" can't go in {label}: {why}.");

        double[] ParseNumbers(int count)
        {
            var parts = t.Split(',');
            if (parts.Length != count) throw Fail($"it takes {count} numbers separated by commas");
            var nums = new double[count];
            for (var i = 0; i < count; i++)
            {
                if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
                    throw Fail($"it takes {count} numbers separated by commas");
                nums[i] = v;
            }
            return nums;
        }

        switch (shape)
        {
            case NumberFieldShape:
                return JsonValue.Create(ParseNumbers(1)[0]);
            case VectorFieldShape vs:
                return DoubleArrayNode(ParseNumbers(vs.Size));
            case RotationFieldShape:
                return DoubleArrayNode(ParseNumbers(3));
            case ColorFieldShape:
            {
                var parts = t.Split(',');
                if (parts.Length == 3)
                {
                    var rgb = ParseNumbers(3);
                    return DoubleArrayNode([rgb[0], rgb[1], rgb[2], 1.0]);
                }
                return DoubleArrayNode(ParseNumbers(4));
            }
            case BoolFieldShape:
                if (t is "true" or "1") return JsonValue.Create(true);
                if (t is "false" or "0") return JsonValue.Create(false);
                throw Fail("it takes true or false");
            case EnumFieldShape en:
                if (en.Options.Contains(t, StringComparer.Ordinal)) return JsonValue.Create(t);
                throw Fail($"it takes one of {string.Join(", ", en.Options)}");
            case FlagsFieldShape flags:
                if (uint.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var sum)) return JsonValue.Create((long)sum);
                throw Fail($"it takes the sum of what is on: {string.Join(", ", flags.Flags.Select(static flag => $"{flag.Bit} for {flag.Name}"))}");
            case StringFieldShape:
                return JsonValue.Create(raw);
            case AssetFieldShape af:
                if (t.Length == 0) return null;
                var resolved = await _options.Assets.RefFromAsync(af.AssetKind, t);
                return resolved is not null
                    ? JsonValue.Create(resolved)
                    : throw Fail($"it takes the Asset Id or path of a {af.AssetKind} Asset, or a reference to one");
            default:
                throw Fail("the field is not editable");
        }
    }

    private static JsonNode? ToDisplay(FieldShape shape, JsonNode? wire)
    {
        if (shape is RotationFieldShape)
        {
            var q = ReadDoubleArray(wire, 4) ?? [0.0, 0.0, 0.0, 1.0];
            var euler = TryGetCachedEuler(q, out var cached) ? cached : InspectorSchema.EulerOf(q);
            return DoubleArrayNode(euler);
        }
        if (shape is ColorFieldShape cf)
        {
            var raw = ReadDoubleArray(wire, cf.Alpha ? 4 : 3) ?? (cf.Alpha ? [0.0, 0.0, 0.0, 1.0] : [0.0, 0.0, 0.0]);
            var r = cf.Linear ? ToSrgb(raw[0]) : raw[0];
            var g = cf.Linear ? ToSrgb(raw[1]) : raw[1];
            var b = cf.Linear ? ToSrgb(raw[2]) : raw[2];
            var a = cf.Alpha && raw.Length > 3 ? raw[3] : 1.0;
            return DoubleArrayNode([r, g, b, a]);
        }
        if (shape is BoolFieldShape { Number: true }) return JsonNodeHelpers.TryGetDouble(wire, out var flag) ? JsonValue.Create(flag != 0.0) : null;
        if (shape is NamesFieldShape) return string.Join(", ", (wire as JsonArray ?? []).Select(static name => name?.ToString()));
        return shape is NumberFieldShape { Radians: true } or VectorFieldShape { Radians: true } ? EachNumber(wire, InspectorSchema.DegreesOf) : wire?.DeepClone();
    }

    private static JsonNode? EachNumber(JsonNode? node, Func<double, double> change) => node is JsonArray array
        ? new JsonArray([.. array.Select(one => EachNumber(one, change))])
        : JsonNodeHelpers.TryGetDouble(node, out var number) ? JsonValue.Create(change(number)) : node?.DeepClone();

    private static JsonNode? ToWire(FieldShape shape, JsonNode? display)
    {
        if (shape is RotationFieldShape)
        {
            var e = ReadDoubleArray(display, 3) ?? [0.0, 0.0, 0.0];
            var q = InspectorSchema.QuaternionOf(e);
            SetCachedEuler(q, e);
            return DoubleArrayNode(q);
        }
        if (shape is ColorFieldShape cf)
        {
            var c = ReadDoubleArray(display, 4) ?? [0.0, 0.0, 0.0, 1.0];
            var r = cf.Linear ? ToLinear(c[0]) : c[0];
            var g = cf.Linear ? ToLinear(c[1]) : c[1];
            var b = cf.Linear ? ToLinear(c[2]) : c[2];
            return cf.Alpha ? DoubleArrayNode([r, g, b, c[3]]) : DoubleArrayNode([r, g, b]);
        }
        if (shape is BoolFieldShape { Number: true }) return JsonNodeHelpers.TryGetBool(display, out var on) ? JsonValue.Create(on ? 1 : 0) : null;
        if (shape is NamesFieldShape) return JsonNodeHelpers.TryGetString(display, out var names) ? JsonUtil.StringArray(names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) : null;
        return shape switch
        {
            NumberFieldShape { Radians: true, Spec: var spec } => EachNumber(display, degrees => InspectorSchema.RadiansOf(degrees, spec)),
            VectorFieldShape { Radians: true, Spec: var spec } => EachNumber(display, degrees => InspectorSchema.RadiansOf(degrees, spec)),
            _ => display?.DeepClone(),
        };
    }

    private static double ToSrgb(double c) =>
        c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(Math.Max(0.0, c), 1.0 / 2.4) - 0.055;

    private static double ToLinear(double c) =>
        c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static UiNode Caption(BuildContext ctx, string key, string content, bool verbatim = false) => new()
    {
        Key = key,
        Style = new UiStyle { Color = ctx.Tokens.Color.Text.Tertiary, MinWidth = 0.0 },
        Text = new UiText(content, EditorControls.TextStyleOf(ctx.Tokens.Type.Caption), Verbatim: verbatim),
    };

    /// <summary>Rows between the edges of the Panel. Their fields end where the heads of the cards do.</summary>
    private static UiNode Body(IReadOnlyList<UiNode> rows) => new()
    {
        Key = "body",
        Style = new UiStyle { FlexDirection = FlexDirection.Column, Padding = new Edges(0.0, 8.0, 0.0, 12.0) },
        Children = rows,
    };

    private static UiNode Row(UiNode node) => new() { Key = $"{node.Key}-row", Children = [node] };

    private static JsonNode? GetIn(JsonNode? root, ReadOnlySpan<string> path)
    {
        var cur = root;
        foreach (var seg in path)
        {
            if (cur is JsonObject obj) cur = obj[seg];
            else if (cur is JsonArray arr && int.TryParse(seg, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i >= 0 && i < arr.Count)
                cur = arr[i];
            else return null;
        }
        return cur;
    }

    private static JsonNode? SetIn(JsonNode? root, ReadOnlySpan<string> path, JsonNode? value)
    {
        if (path.IsEmpty) return value?.DeepClone();
        var head = path[0];
        var rest = path[1..];
        if (root is JsonArray arr && int.TryParse(head, NumberStyles.None, CultureInfo.InvariantCulture, out var idx))
        {
            var copy = new JsonArray();
            for (var i = 0; i < arr.Count; i++)
                copy.Add(i == idx ? SetIn(arr[i], rest, value) : arr[i]?.DeepClone());
            return copy;
        }
        var objCopy = root is JsonObject obj ? (JsonObject)obj.DeepClone() : new JsonObject();
        objCopy[head] = SetIn(objCopy[head], rest, value);
        return objCopy;
    }

    private static JsonNode? PatchOf(ReadOnlySpan<string> path, JsonNode? value)
    {
        var cur = value;
        for (var i = path.Length - 1; i >= 0; i--)
            cur = new JsonObject { [path[i]] = cur };
        return cur;
    }

    private static double[]? ReadDoubleArray(JsonNode? node, int length)
    {
        if (node is not JsonArray arr || arr.Count < length) return null;
        var outArr = new double[length];
        for (var i = 0; i < length; i++)
        {
            if (!JsonNodeHelpers.TryGetDouble(arr[i], out outArr[i])) return null;
        }
        return outArr;
    }

    private static JsonArray DoubleArrayNode(IReadOnlyList<double> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        return arr;
    }

    private static bool IsTrue(JsonNode? node) =>
        JsonNodeHelpers.TryGetBool(node, out var b) && b;

    private static Dictionary<string, JsonObject> ParseSchemaMap(JsonNode? node)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach (var (k, v) in obj)
            {
                if (v is JsonObject so) map[k] = so;
            }
        }
        return map;
    }

    private static Dictionary<string, JsonNode?> ParseValueMap(JsonNode? node)
    {
        var map = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach (var (k, v) in obj)
                map[k] = v?.DeepClone();
        }
        return map;
    }

    /// <summary>Bumps the panel's version and asks the shell to rebuild, for example when shared <see cref="EditorFields"/> change.</summary>
    public void Invalidate()
    {
        _version++;
        _options.Rebuild();
    }
}
