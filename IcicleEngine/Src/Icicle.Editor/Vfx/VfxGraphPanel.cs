using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Vfx;

public sealed record VfxGraphOptions(
    AppSession Main,
    IAssetCatalogue Assets,
    EditorFields Fields,
    IMenuController Menus,
    Func<UiSurface?> Surface,
    Action<string, CommandSource> Run,
    Action<Func<MessageCatalog, string>> Status,
    Action<EditorToast> Toast,
    Action Rebuild,
    Func<double> Now,
    ILayoutStore? Store = null,
    Func<CommandContext, string, string?, string?, Task<(bool Picked, string? Ref)>>? PickAssetAsync = null,
    Func<string, string, Task<string?>>? RefFromTextAsync = null,
    Func<ShownAsset, string, IReadOnlyList<MenuEntry>>? AssetMenuEntries = null,
    Func<Selection<string>>? Selection = null,
    Func<bool>? Playing = null,
    AppSession? Game = null,
    Func<Task>? RelistAssets = null,
    Func<string?>? AssetsDir = null);

/// <summary>
/// The VFX Graph Panel: renders an authored <c>.vfx</c> asset as pannable/zoomable stage node cards
/// and quadratic Bezier wires backed by <see cref="VfxGraphModel"/> and <see cref="AssetDocument{T}"/>,
/// with event-pin wiring and cycle checks, persisted node positions, live sidebar field editing via
/// <see cref="FieldGestures"/>, undo/redo integration, and all eight <c>vfx.*</c> commands.
/// </summary>
public sealed class VfxGraphPanel : IEditorPanel
{
    public const string VfxKind = "icicle.vfx";
    private const string ParticleSystemComponent = "icicle.ParticleSystem";
    private const string CanvasKey = "vfx-canvas";
    private const double PinHitPx = 8.0;
    private const double WireHitPx = 5.0;
    private const double SidebarWidth = 288.0;
    private const int MaxCurveStops = 8;
    private const int MaxRecent = 6;
    private const int MaxProjectAssets = 8;

    private enum ParamKind
    {
        Number,
        Vector,
        Color,
        Toggle,
        Choice,
        Text,
        Asset,
        List,
    }

    private sealed record ListSpec(
        IReadOnlyList<ParamSpec> Item,
        Func<JsonNode?, JsonNode> Fresh,
        string AddKey,
        string RemoveKey,
        string ItemNameKey,
        int? Max = null);

    private sealed record ParamSpec(
        string Key,
        string[] Path,
        ParamKind Kind,
        int Size = 3,
        NumberSpec? Number = null,
        string[]? Options = null,
        string? AssetKind = null,
        Func<JsonNode>? Fallback = null,
        Func<JsonObject, bool>? When = null,
        ListSpec? List = null);

    private sealed record SlotListRef(string[] Path, int Index);
    private sealed record FieldSlot(int EmitterIndex, ParamSpec Param, SlotListRef? List = null);

    private sealed record ScreenCurve(string Id, VfxWire Wire, VfxVec2[] Points);

    private abstract record TargetState;
    private sealed record NoTarget : TargetState;
    private sealed record NonParticleTarget(string Entity) : TargetState;
    private sealed record ParticleTarget(JsonNode Entity, string? EffectRef, string? EffectPath) : TargetState;

    private abstract class GestureState;
    private sealed class PanGesture : GestureState;
    private sealed class MoveGesture(
        VfxVec2 start,
        Dictionary<string, VfxVec2> starts,
        Dictionary<string, VfxVec2> before) : GestureState
    {
        public VfxVec2 Start { get; } = start;
        public Dictionary<string, VfxVec2> Starts { get; } = starts;
        public Dictionary<string, VfxVec2> Before { get; } = before;
        public bool Moved { get; set; }
    }
    private sealed class BoxGesture(VfxVec2 start, InputModifier modifiers) : GestureState
    {
        public VfxVec2 Start { get; } = start;
        public VfxVec2 At { get; set; } = start;
        public InputModifier Modifiers { get; } = modifiers;
        public bool Moved { get; set; }
    }
    private sealed class ConnectGesture(VfxPinInfo from, int? detach, VfxVec2 at) : GestureState
    {
        public VfxPinInfo From { get; } = from;
        public int? Detach { get; } = detach;
        public VfxVec2 At { get; set; } = at;
    }

    private sealed class DelegateUndoAction(Func<Task> undo, Func<Task> redo) : IUndoAction
    {
        public Task UndoAsync(bool force) => undo();
        public Task RedoAsync(bool force) => redo();
    }

    private sealed class DocFieldTarget<T>(
        string key,
        UndoLabel label,
        UndoStack undo,
        Func<T> start,
        Func<T, JsonObject> set,
        AssetDocument<JsonObject> document) : IFieldTarget<T, T, JsonObject>
    {
        public string Key => key;
        public UndoLabel Label => label;
        public UndoStack Undo => undo;
        public T Start() => start();
        public JsonObject Next(T from, Func<T, T> apply) => set(apply(from));
        public void Preview(JsonObject next, IUndoRecorder group) => document.Preview(next);
        public Task WriteAsync(JsonObject next, IUndoRecorder group) => document.CommitAsync(next, group);
        public Task RevertAsync() => document.RevertAsync();
    }

    private static readonly NumberSpec SecondsSpec = new(Min: 0.0, Unit: "s");

    private static readonly ParamSpec LifeTimeParam = new(
        "time",
        ["0"],
        ParamKind.Number,
        Number: new NumberSpec(Min: 0.0, Max: 1.0, SoftMin: 0.0, SoftMax: 1.0));

    private static bool HasSubEmitter(JsonObject e) =>
        VfxGraphModel.ValueAt(e, "spawn", "subEmitter") is not null;

    private static string LocalForceKind(JsonObject e) =>
        JsonNodeHelpers.TryGetString(VfxGraphModel.ValueAt(e, "update", "localForce", "kind"), out var k) ? k : "none";

    private static string? RenderModeOf(JsonObject e) =>
        JsonNodeHelpers.TryGetString(VfxGraphModel.ValueAt(e, "render", "mode"), out var m) ? m : null;

    private static string? CollisionModeOf(JsonObject e) =>
        JsonNodeHelpers.TryGetString(VfxGraphModel.ValueAt(e, "update", "collision", "mode"), out var m) ? m : null;

    private static JsonArray MakeDoubleArray(params ReadOnlySpan<double> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        return arr;
    }

    private static Func<JsonNode?, JsonNode> NextCurveKey(double[] first) =>
        last =>
        {
            var arr = new JsonArray();
            if (last is JsonArray la && la.Count > 0)
            {
                arr.Add((JsonNode?)JsonValue.Create(1.0));
                for (var i = 1; i < la.Count; i++) arr.Add(la[i]?.DeepClone());
            }
            else
            {
                foreach (var v in first) arr.Add((JsonNode?)JsonValue.Create(v));
            }
            return arr;
        };

    private static readonly Dictionary<VfxNodeKind, ParamSpec[]> ParamsByKind = new()
    {
        [VfxNodeKind.Spawn] =
        [
            new("name", ["name"], ParamKind.Text),
            new("rate", ["spawn", "rate"], ParamKind.Number, Number: new NumberSpec(Min: 0.0, Unit: "/s")),
            new("capacity", ["capacity"], ParamKind.Number, Number: new NumberSpec(Integer: true, Min: 1.0, Max: 262_144.0)),
            new("duration", ["duration"], ParamKind.Number, Number: SecondsSpec with { Min = 0.0001 }),
            new("startDelay", ["startDelay"], ParamKind.Number, Number: SecondsSpec),
            new("looping", ["looping"], ParamKind.Toggle),
            new("prewarm", ["prewarm"], ParamKind.Toggle),
            new("lifetime", ["init", "lifetime"], ParamKind.Vector, Size: 2, Number: SecondsSpec),
            new("speed", ["init", "speed"], ParamKind.Vector, Size: 2),
            new("size", ["init", "size"], ParamKind.Vector, Size: 2, Number: new NumberSpec(Min: 0.0)),
            new("color", ["init", "color"], ParamKind.Color),
            new("triggerCount", ["spawn", "subEmitter", "count"], ParamKind.Number,
                Number: new NumberSpec(Integer: true, Min: 1.0, Max: 1024.0), When: HasSubEmitter),
            new("inheritVelocity", ["spawn", "subEmitter", "inheritVelocity"], ParamKind.Number,
                Number: new NumberSpec(Min: 0.0, Max: 10.0), When: HasSubEmitter),
            new("inheritColor", ["spawn", "subEmitter", "inheritColor"], ParamKind.Toggle, When: HasSubEmitter),
            new("bursts", ["spawn", "bursts"], ParamKind.List, List: new ListSpec(
                Item:
                [
                    new("time", ["time"], ParamKind.Number, Number: SecondsSpec),
                    new("count", ["count"], ParamKind.Number, Number: new NumberSpec(Integer: true, Min: 0.0)),
                    new("cycles", ["cycles"], ParamKind.Number, Number: new NumberSpec(Integer: true, Min: 0.0)),
                    new("interval", ["interval"], ParamKind.Number, Number: SecondsSpec),
                ],
                Fresh: static _ => new JsonObject
                {
                    ["time"] = 0.0,
                    ["count"] = 10,
                    ["cycles"] = 1,
                    ["interval"] = 0.0,
                },
                AddKey: "addBurst",
                RemoveKey: "removeBurst",
                ItemNameKey: "burst")),
        ],
        [VfxNodeKind.Shape] =
        [
            new("shape", ["shape", "kind"], ParamKind.Choice,
                Options: ["point", "sphere", "hemisphere", "box", "cone", "circle", "ring"]),
            new("radius", ["shape", "radius"], ParamKind.Number, Number: new NumberSpec(Min: 0.0)),
            new("angle", ["shape", "angle"], ParamKind.Number, Number: new NumberSpec(Min: 0.0, Max: Math.PI)),
            new("thickness", ["shape", "thickness"], ParamKind.Number, Number: new NumberSpec(Min: 0.0, Max: 1.0)),
            new("halfExtents", ["shape", "halfExtents"], ParamKind.Vector, Number: new NumberSpec(Min: 0.0)),
            new("offset", ["shape", "offset"], ParamKind.Vector),
        ],
        [VfxNodeKind.Forces] =
        [
            new("gravity", ["update", "gravity"], ParamKind.Vector),
            new("drag", ["update", "drag"], ParamKind.Number, Number: new NumberSpec(Min: 0.0)),
            new("turbulence", ["update", "turbulence", "strength"], ParamKind.Number, Number: new NumberSpec(Min: 0.0)),
            new("turbulenceFrequency", ["update", "turbulence", "frequency"], ParamKind.Number, Number: new NumberSpec(Min: 0.0001)),
            new("localForce", ["update", "localForce", "kind"], ParamKind.Choice, Options: ["none", "attractor", "vortex"]),
            new("localForceStrength", ["update", "localForce", "strength"], ParamKind.Number),
            new("localForceCenter", ["update", "localForce", "center"], ParamKind.Vector, When: static e => LocalForceKind(e) != "none"),
            new("localForceAxis", ["update", "localForce", "axis"], ParamKind.Vector,
                Fallback: static () => MakeDoubleArray(0.0, 1.0, 0.0), When: static e => LocalForceKind(e) == "vortex"),
            new("localForceFalloff", ["update", "localForce", "falloff"], ParamKind.Number,
                Number: new NumberSpec(Min: 0.0, Max: 4.0),
                Fallback: static () => JsonValue.Create(1.0)!,
                When: static e => LocalForceKind(e) != "none"),
            new("sizeOverLife", ["update", "sizeOverLife"], ParamKind.List, List: new ListSpec(
                Item: [LifeTimeParam, new("size", ["1"], ParamKind.Number, Number: new NumberSpec(Min: 0.0))],
                Fresh: NextCurveKey([0.0, 1.0]),
                AddKey: "addSizeKey",
                RemoveKey: "removeSizeKey",
                ItemNameKey: "key",
                Max: MaxCurveStops)),
            new("colorOverLife", ["update", "colorOverLife"], ParamKind.List, List: new ListSpec(
                Item: [LifeTimeParam, new("color", ["1"], ParamKind.Color)],
                Fresh: NextCurveKey([0.0, 1.0, 1.0, 1.0, 1.0]),
                AddKey: "addColorKey",
                RemoveKey: "removeColorKey",
                ItemNameKey: "key",
                Max: MaxCurveStops)),
        ],
        [VfxNodeKind.Collision] =
        [
            new("collisionMode", ["update", "collision", "mode"], ParamKind.Choice,
                Options: ["plane", "depthBuffer", "globalSdf"]),
            new("bounce", ["update", "collision", "bounce"], ParamKind.Number, Number: new NumberSpec(Min: 0.0, Max: 1.0)),
            new("friction", ["update", "collision", "friction"], ParamKind.Number, Number: new NumberSpec(Min: 0.0, Max: 1.0)),
            new("planeDistance", ["update", "collision", "planeDistance"], ParamKind.Number,
                When: static e => CollisionModeOf(e) == "plane"),
            new("killOnHit", ["update", "collision", "killOnHit"], ParamKind.Toggle),
        ],
        [VfxNodeKind.Output] =
        [
            new("renderMode", ["render", "mode"], ParamKind.Choice,
                Options: ["billboard", "stretchedBillboard", "horizontalBillboard", "ribbon", "mesh"]),
            new("texture", ["render", "texture"], ParamKind.Asset, AssetKind: "icicle.texture"),
            new("mesh", ["render", "mesh"], ParamKind.Asset, AssetKind: "icicle.mesh",
                When: static e => RenderModeOf(e) == "mesh"),
            new("ribbonWidth", ["render", "ribbon", "width"], ParamKind.Number,
                Number: new NumberSpec(Min: 0.0001),
                Fallback: static () => JsonValue.Create(0.15)!,
                When: static e => RenderModeOf(e) == "ribbon"),
            new("ribbonUvMode", ["render", "ribbon", "uvMode"], ParamKind.Choice,
                Options: ["stretch", "tile"],
                Fallback: static () => JsonValue.Create("stretch")!,
                When: static e => RenderModeOf(e) == "ribbon"),
            new("ribbonUvTileLength", ["render", "ribbon", "uvTileLength"], ParamKind.Number,
                Number: new NumberSpec(Min: 0.0001),
                Fallback: static () => JsonValue.Create(1.0)!,
                When: static e => RenderModeOf(e) == "ribbon"),
            new("ribbonMinVertexDistance", ["render", "ribbon", "minVertexDistance"], ParamKind.Number,
                Number: new NumberSpec(Min: 0.0),
                Fallback: static () => JsonValue.Create(0.05)!,
                When: static e => RenderModeOf(e) == "ribbon"),
            new("blend", ["render", "blend"], ParamKind.Choice, Options: ["alpha", "additive", "premultiplied"]),
            new("sortMode", ["render", "sortMode"], ParamKind.Choice, Options: ["none", "byDistance", "byAge"]),
            new("softParticleFade", ["render", "softParticleFade"], ParamKind.Number, Number: new NumberSpec(Min: 0.0)),
            new("velocityStretch", ["render", "velocityStretch"], ParamKind.Number, Number: new NumberSpec(Min: 0.0)),
            new("lit", ["render", "lit"], ParamKind.Toggle),
            new("castShadow", ["render", "castShadow"], ParamKind.Toggle),
        ],
    };

    private static readonly JsonObject OpenArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject> { ["path"] = JsonSchemaValidator.StringSchema() },
        required: ["path"]);

    private static readonly JsonObject NewArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["name"] = JsonSchemaValidator.StringSchema(),
            ["folder"] = JsonSchemaValidator.StringSchema(),
        });

    private static readonly JsonObject AddArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["node"] = JsonSchemaValidator.EnumSchema("emitter", "collision"),
            ["emitter"] = JsonSchemaValidator.IntegerSchema(),
        },
        required: ["node"]);

    private static readonly JsonObject DeleteArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["nodes"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
        });

    private static readonly JsonObject MoveNodeArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["node"] = JsonSchemaValidator.StringSchema(),
            ["x"] = JsonSchemaValidator.NumberSchema(),
            ["y"] = JsonSchemaValidator.NumberSchema(),
        },
        required: ["node", "x", "y"]);

    private static readonly JsonObject ConnectArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["from"] = JsonSchemaValidator.StringSchema(),
            ["to"] = JsonSchemaValidator.StringSchema(),
        },
        required: ["from", "to"]);

    private static readonly JsonObject DisconnectArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["emitter"] = JsonSchemaValidator.IntegerSchema(min: 0),
        },
        required: ["emitter"]);

    private readonly VfxGraphOptions _options;
    private readonly AssetDocuments<JsonObject> _documents;
    private readonly FieldGestures _gestures;
    private readonly Dictionary<string, VfxView> _views = new(StringComparer.Ordinal);
    private Dictionary<string, Dictionary<string, VfxVec2>> _places = new(StringComparer.Ordinal);
    private List<string> _recent = [];

    private AssetDocument<JsonObject>? _open;
    private string? _openRef;
    private bool _autoLinked;
    private TargetState _target = new NoTarget();
    private string _followed = string.Empty;
    private int _resolving;
    private Selection<string> _selection = Selection<string>.Empty;
    private string? _selectedWire;
    private GestureState? _gesture;
    private string? _hoverPin;
    private VfxVec2? _pointer;
    private VfxVec2? _placeAt;
    private DesignTokens? _tokens;
    private EditorCommandRegistry? _registry;
    private string _drawnFor = string.Empty;
    private bool _playing;
    private int _version;

    public VfxGraphPanel(VfxGraphOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _playing = options.Playing?.Invoke() ?? false;
        _gestures = new FieldGestures(
            options.Now,
            () => _tokens?.Motion.Delay.KeyBurst ?? KeyBurstTracker.DefaultWindowMs);

        _documents = new AssetDocuments<JsonObject>(new AssetDocumentsOptions<JsonObject>(
            Main: options.Main,
            Kind: VfxKind,
            Extension: AssetSuffixes.Vfx,
            Decode: static (info, json) =>
            {
                var state = JsonNodeHelpers.TryGetString(info["state"], out var st) ? st : "ready";
                if (!string.Equals(state, "ready", StringComparison.Ordinal))
                {
                    var err = JsonNodeHelpers.TryGetString(info["error"], out var e) ? e : $"Asset state is \"{state}\".";
                    throw new InvalidOperationException(err);
                }
                if (info["details"] is JsonObject details)
                    return Task.FromResult((JsonObject)details.DeepClone());
                return Task.FromResult(json is not null ? (JsonObject)json.DeepClone() : new JsonObject());
            },
            NameOf: options.Assets.NameOf,
            Encode: static doc => doc,
            Toast: options.Toast,
            Rebuild: Bump));

        options.Assets.OnChanged(() =>
        {
            _followed = string.Empty;
            var save = false;
            if (_open is not null)
            {
                _documents.Changed([Paths.FileOf(_open.Path)]);
                var path = _openRef is null ? null : _options.Assets.PathOf(_openRef);
                if (path is not null)
                {
                    if (!string.Equals(path, _open.Path, StringComparison.Ordinal) &&
                        _options.Assets.AssetOf(path) is not null)
                    {
                        var oldPath = _open.Path;
                        if (_views.TryGetValue(oldPath, out var existingView))
                            _views[path] = existingView;
                        _places[path] = new Dictionary<string, VfxVec2>(PlacesOf(oldPath), StringComparer.Ordinal);
                        RenameRecent(_recent, oldPath, path);
                        save = true;
                        _open = _documents.At(path);
                    }
                    _openRef = _options.Assets.RefOf(VfxKind, path) ?? $"{VfxKind}:{path}";
                }
            }
            if (PruneRecent()) save = true;
            if (save) SavePlaces();
            Bump();
        });
    }

    /// <inheritdoc />
    public int Version
    {
        get
        {
            var isPlaying = _options.Playing?.Invoke() ?? false;
            if (isPlaying != _playing)
            {
                _playing = isPlaying;
                _version++;
            }
            var c = CanvasBox();
            if (c is not null && !string.Equals(SizeOf(c), _drawnFor, StringComparison.Ordinal))
                _version++;
            return _version;
        }
    }

    /// <summary>Marks the panel's build boundary dirty when owned <see cref="EditorFields"/> updates inline text.</summary>
    public void Invalidate() => _version++;

    private void Bump()
    {
        _version++;
        _options.Rebuild();
    }

    /// <summary>Notifies the VFX Graph that components changed in <c>main</c> (null triggers full reread).</summary>
    public void Changed(IReadOnlySet<string>? components)
    {
        if (components is null || components.Contains(ParticleSystemComponent))
            _followed = string.Empty;
    }

    /// <summary>Forgets the open asset and loads persisted node positions for the newly opened project.</summary>
    public async Task OpenedAsync()
    {
        EditorAsync.Track(_gestures.CancelAsync(), "vfx.cancel_gestures");
        _resolving++;
        _followed = string.Empty;
        _target = new NoTarget();
        _open = null;
        _openRef = null;
        _autoLinked = false;
        _views.Clear();
        _selection = Selection<string>.Empty;
        _selectedWire = null;
        _gesture = null;
        _hoverPin = null;
        string? text = null;
        if (_options.Store is not null)
        {
            try { text = await _options.Store.ReadAsync(); }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpectedParseOrIo("vfx.load_places", ex);
                text = null;
            }
        }
        (_places, _recent) = ParseStore(text);
        Bump();
    }

    private static (Dictionary<string, Dictionary<string, VfxVec2>> Places, List<string> Recent) ParseStore(string? text)
    {
        var places = new Dictionary<string, Dictionary<string, VfxVec2>>(StringComparer.Ordinal);
        var recent = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return (places, recent);
        try
        {
            var root = TomlCodec.Parse(text);
            if (root["recent"] is JsonArray recentArr)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in recentArr)
                {
                    if (JsonNodeHelpers.TryGetString(item, out var p) && p.Length > 0 && seen.Add(p))
                    {
                        recent.Add(p);
                        if (recent.Count >= MaxRecent) break;
                    }
                }
            }
            foreach (var (assetPath, nodeMap) in root)
            {
                if (nodeMap is not JsonObject mo) continue;
                var map = new Dictionary<string, VfxVec2>(StringComparer.Ordinal);
                foreach (var (nodeId, coords) in mo)
                {
                    if (coords is JsonArray ca && ca.Count >= 2 &&
                        JsonNodeHelpers.TryGetDouble(ca[0], out var x) &&
                        JsonNodeHelpers.TryGetDouble(ca[1], out var y))
                    {
                        map[nodeId] = new VfxVec2(x, y);
                    }
                }
                places[assetPath] = map;
            }
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpectedParseOrIo("vfx.parse_places", ex);
            return (new Dictionary<string, Dictionary<string, VfxVec2>>(StringComparer.Ordinal), []);
        }
        return (places, recent);
    }

    private string EmitPlacesToml()
    {
        var root = new JsonObject();
        if (_recent.Count > 0)
            root["recent"] = JsonUtil.StringArray(_recent);
        foreach (var (assetPath, map) in _places)
        {
            var mo = new JsonObject();
            foreach (var (nodeId, vec) in map)
                mo[nodeId] = MakeDoubleArray(vec.X, vec.Y);
            root[assetPath] = mo;
        }
        return TomlCodec.Emit(root);
    }

    private void RecordRecent(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _recent.RemoveAll(p => string.Equals(p, path, StringComparison.Ordinal));
        _recent.Insert(0, path);
        if (_recent.Count > MaxRecent)
            _recent.RemoveRange(MaxRecent, _recent.Count - MaxRecent);
        SavePlaces();
    }

    internal static void RenameRecent(List<string> recent, string oldPath, string newPath)
    {
        var idx = recent.FindIndex(p => string.Equals(p, oldPath, StringComparison.Ordinal));
        if (idx < 0) return;
        recent[idx] = newPath;
        for (var i = recent.Count - 1; i >= 0; i--)
        {
            if (i != idx && string.Equals(recent[i], newPath, StringComparison.Ordinal))
                recent.RemoveAt(i);
        }
    }

    private bool PruneRecent()
    {
        if (_recent.Count == 0) return false;
        var existing = new HashSet<string>(ProjectVfxPaths(), StringComparer.Ordinal);
        var before = _recent.Count;
        _recent.RemoveAll(p => !existing.Contains(p) || _options.Assets.AssetOf(p) is null);
        return _recent.Count != before;
    }

    private void SavePlaces()
    {
        if (_options.Store is null) return;
        EditorAsync.Track(_options.Store.WriteAsync(EmitPlacesToml()), "vfx.save_places");
    }

    private LaidOutUiNode? CanvasBox() => _options.Surface()?.Tree.FindKey(CanvasKey);

    private static string SizeOf(LaidOutUiNode? c) =>
        c is null ? "0x0" : string.Create(CultureInfo.InvariantCulture, $"{c.Width}x{c.Height}");

    private Dictionary<string, VfxVec2> PlacesOf(string path)
    {
        if (!_places.TryGetValue(path, out var map))
        {
            map = new Dictionary<string, VfxVec2>(StringComparer.Ordinal);
            _places[path] = map;
        }
        return map;
    }

    private VfxVec2 PositionOf(string id) =>
        _open is not null && _places.TryGetValue(_open.Path, out var map) && map.TryGetValue(id, out var pos)
            ? pos
            : VfxGraphModel.AutoPosition(id);

    private VfxView CurrentView() =>
        _open is not null && _views.TryGetValue(_open.Path, out var v) ? v : new VfxView(24.0, 48.0, 1.0);

    private void SetView(VfxView next)
    {
        if (_open is not null) _views[_open.Path] = next;
        Bump();
    }

    private VfxVec2 LocalPoint(double x, double y)
    {
        var c = CanvasBox();
        return new VfxVec2(x - (c?.X ?? 0.0), y - (c?.Y ?? 0.0));
    }

    private void ShowPlaces(string path, IReadOnlyDictionary<string, VfxVec2> to)
    {
        _places[path] = new Dictionary<string, VfxVec2>(to, StringComparer.Ordinal);
        SavePlaces();
        Bump();
    }

    private async Task CommitMovedAsync(JsonObject next, Dictionary<string, VfxVec2> after, IUndoRecorder group)
    {
        if (_open is null) return;
        var doc = _open;
        var path = doc.Path;
        var before = new Dictionary<string, VfxVec2>(PlacesOf(path), StringComparer.Ordinal);
        ShowPlaces(path, after);
        try
        {
            await doc.CommitAsync(next, group, new CommitOptions(
                Rejects: true,
                Undone: () => ShowPlaces(path, before),
                Redone: () => ShowPlaces(path, after)));
        }
        catch (Exception)
        {
            ShowPlaces(path, before);
            throw;
        }
    }

    /// <summary>Loads or refreshes <paramref name="path"/> in the VFX Graph panel.</summary>
    public void Load(string path) => LoadCore(path, autoLinked: false);

    private void LoadCore(string path, bool autoLinked)
    {
        ArgumentNullException.ThrowIfNull(path);
        _documents.Changed([path]);
        if (_open is not null && string.Equals(_open.Path, path, StringComparison.Ordinal))
        {
            if (!autoLinked) _autoLinked = false;
            return;
        }
        EditorAsync.Track(_gestures.CancelAsync(), "vfx.cancel_gestures");
        _open = _documents.At(path);
        _openRef = _options.Assets.RefOf(VfxKind, path) ?? $"{VfxKind}:{path}";
        _autoLinked = autoLinked;
        _selection = Selection<string>.Empty;
        _selectedWire = null;
        _gesture = null;
        RecordRecent(path);
        Bump();
    }

    private static bool SameTarget(TargetState a, TargetState b) => (a, b) switch
    {
        (NoTarget, NoTarget) => true,
        (NonParticleTarget na, NonParticleTarget nb) => string.Equals(na.Entity, nb.Entity, StringComparison.Ordinal),
        (ParticleTarget pa, ParticleTarget pb) =>
            JsonNode.DeepEquals(pa.Entity, pb.Entity) &&
            string.Equals(pa.EffectRef, pb.EffectRef, StringComparison.Ordinal) &&
            string.Equals(pa.EffectPath, pb.EffectPath, StringComparison.Ordinal),
        _ => false,
    };

    private async Task<TargetState> ReadTargetAsync(string active)
    {
        var app = (_options.Playing?.Invoke() ?? false) &&
            _options.Game is not null &&
            SelectionIds.TryParseEntityNumber(active, out _)
            ? _options.Game
            : _options.Main;

        JsonObject? read;
        try
        {
            read = await app.CallAsync("world.get_components", new JsonObject
            {
                ["entity"] = JsonValue.Create(active),
                ["components"] = JsonUtil.StringArray([ParticleSystemComponent]),
            }) as JsonObject;
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("vfx.read_target", ex);
            return new NoTarget();
        }
        if (read is null) return new NoTarget();

        var comps = read["components"] as JsonObject;
        if (comps?[ParticleSystemComponent] is not JsonObject psObj)
            return new NonParticleTarget(active);

        var entityRef = read["sceneId"] is JsonValue sv && JsonNodeHelpers.TryGetString(sv, out _)
            ? sv.DeepClone()
            : read["entity"]?.DeepClone() ?? JsonValue.Create(active)!;

        var effectRef = JsonNodeHelpers.TryGetString(psObj["effect"], out var er) && !string.IsNullOrWhiteSpace(er)
            ? er.Trim()
            : null;
        string? effectPath = null;
        if (effectRef is not null)
        {
            var resolved = _options.Assets.PathOf(effectRef);
            if (resolved is not null &&
                _options.Assets.AssetOf(resolved) is not null &&
                ProjectVfxPaths().Contains(resolved, StringComparer.Ordinal))
            {
                effectPath = resolved;
            }
        }
        return new ParticleTarget(entityRef, effectRef, effectPath);
    }

    private async Task FollowAsync(string? active)
    {
        var token = ++_resolving;
        var next = active is null ? new NoTarget() : await ReadTargetAsync(active);
        if (token != _resolving) return;

        var changed = !SameTarget(_target, next);
        _target = next;

        if (next is ParticleTarget { EffectPath: { } effectPath } && (_open is null || _autoLinked))
        {
            if (_open is null || !string.Equals(_open.Path, effectPath, StringComparison.Ordinal))
            {
                LoadCore(effectPath, autoLinked: true);
                return;
            }
        }

        if (changed) Bump();
    }

    /// <summary>Returns the currently selected node ids.</summary>
    public Selection<string> Selection => _selection;

    /// <summary>Returns the stored or automatic graph position for <paramref name="nodeId"/>.</summary>
    public VfxVec2 GetNodePosition(string nodeId) => PositionOf(nodeId);

    private Task EditFieldAsync<T>(
        string key,
        Func<T> start,
        Func<T, JsonObject> set,
        UndoLabel label,
        FieldEdit<T> edit)
    {
        if (_open is not { HasFile: true } doc) return Task.CompletedTask;
        var target = new DocFieldTarget<T>(key, label, _options.Main.Undo, start, set, doc);
        return _gestures.EditAsync(target, edit);
    }

    // ---- Rendering helpers ----

    private static IconName IconFor(VfxNodeKind kind) => kind switch
    {
        VfxNodeKind.Spawn => IconName.VfxSpawn,
        VfxNodeKind.Shape => IconName.VfxShape,
        VfxNodeKind.Forces => IconName.ForceField,
        VfxNodeKind.Collision => IconName.VfxCollision,
        VfxNodeKind.Output => IconName.VfxOutput,
        _ => IconName.Vfx,
    };

    private static string ProblemKey(VfxConnectProblem problem) => problem switch
    {
        VfxConnectProblem.Direction => "problemDirection",
        VfxConnectProblem.Type => "problemType",
        VfxConnectProblem.Fixed => "problemFixed",
        VfxConnectProblem.Self => "problemSelf",
        VfxConnectProblem.Cycle => "problemCycle",
        VfxConnectProblem.TooManySubEmitters => "problemTooManySubEmitters",
        _ => "problemType",
    };

    private static UiColor PinTypeColor(DesignTokens t, VfxPinType type) =>
        type == VfxPinType.Particles ? t.Color.AssetType.Vfx : t.Color.AssetType.Animation;

    private static int? ScaledIconSize(double zoom)
    {
        var limit = Math.Min(16.0, 16.0 * zoom);
        for (var i = IconCatalog.Sizes.Length - 1; i >= 0; i--)
        {
            if (IconCatalog.Sizes[i] <= limit) return IconCatalog.Sizes[i];
        }
        return null;
    }

    private static UiText ScaledText(DesignTokens t, bool caption, string content, double zoom = 1.0, bool verbatim = false)
    {
        var style = EditorControls.TextStyleOf(caption ? t.Type.Caption : t.Type.Body);
        return new UiText(
            content,
            style with { Size = style.Size * zoom, LineHeight = style.LineHeight * zoom },
            Verbatim: verbatim);
    }

    private static (double X, double Y)[] ToTuples(VfxVec2[] pts)
    {
        var arr = new (double X, double Y)[pts.Length];
        for (var i = 0; i < pts.Length; i++) arr[i] = (pts[i].X, pts[i].Y);
        return arr;
    }

    private List<ScreenCurve> BuildCurves(ImmutableArray<VfxGraphNode> nodes, ImmutableArray<VfxWire> wires, VfxView v)
    {
        var byId = new Dictionary<string, VfxGraphNode>(nodes.Length, StringComparer.Ordinal);
        foreach (var n in nodes) byId[n.Id] = n;

        VfxVec2? EndPoint(VfxPinRef r)
        {
            if (!byId.TryGetValue(r.Node, out var node)) return null;
            foreach (var pin in node.Pins)
            {
                if (string.Equals(pin.Pin, r.Pin, StringComparison.Ordinal))
                    return VfxGraphModel.ToScreen(v, VfxGraphModel.PinPoint(PositionOf(node.Id), pin));
            }
            return null;
        }

        var result = new List<ScreenCurve>(wires.Length);
        foreach (var w in wires)
        {
            var a = EndPoint(w.From);
            var b = EndPoint(w.To);
            if (a.HasValue && b.HasValue)
                result.Add(new ScreenCurve(w.Id, w, VfxGraphModel.WireCurve(a.Value, b.Value)));
        }
        return result;
    }

    private static List<UiVectorStroke> BuildGrid(DesignTokens t, VfxView v, double width, double height)
    {
        var step = 16.0 * v.Zoom;
        while (step < 8.0) step *= 4.0;
        var (r, g, b, a) = t.Color.Border.Subtle;
        var minor = new UiColor(r, g, b, a * 0.5f);
        var lines = new List<UiVectorStroke>();

        var firstX = (int)Math.Floor(-v.X / step);
        for (var i = firstX; i * step + v.X <= width; i++)
        {
            var px = Math.Round(i * step + v.X);
            lines.Add(new UiVectorStroke(
                [(px, 0.0), (px, height)],
                Width: t.Stroke.Hairline,
                Color: i % 4 == 0 ? t.Color.Border.Subtle : minor,
                Cap: UiStrokeCap.Butt));
        }

        var firstY = (int)Math.Floor(-v.Y / step);
        for (var i = firstY; i * step + v.Y <= height; i++)
        {
            var py = Math.Round(i * step + v.Y);
            lines.Add(new UiVectorStroke(
                [(0.0, py), (width, py)],
                Width: t.Stroke.Hairline,
                Color: i % 4 == 0 ? t.Color.Border.Subtle : minor,
                Cap: UiStrokeCap.Butt));
        }
        return lines;
    }

    private static string NodeSummary(VfxGraphNode node, JsonObject emitter, BuildContext ctx)
    {
        var fmt = ctx.Formatters;
        switch (node.Kind)
        {
            case VfxNodeKind.Spawn:
                var rate = JsonNodeHelpers.TryGetDouble(VfxGraphModel.ValueAt(emitter, "spawn", "rate"), out var r) ? r : 0.0;
                return $"{fmt.Decimal(rate, 1)}/s";
            case VfxNodeKind.Shape:
                return JsonNodeHelpers.TryGetString(VfxGraphModel.ValueAt(emitter, "shape", "kind"), out var sk) ? sk : string.Empty;
            case VfxNodeKind.Forces:
                if (VfxGraphModel.ValueAt(emitter, "update", "gravity") is JsonArray ga)
                {
                    var parts = new string[ga.Count];
                    for (var i = 0; i < ga.Count; i++)
                        parts[i] = fmt.Decimal(JsonNodeHelpers.TryGetDouble(ga[i], out var gv) ? gv : 0.0, 1);
                    return string.Join(", ", parts);
                }
                return string.Empty;
            case VfxNodeKind.Collision:
                return JsonNodeHelpers.TryGetString(VfxGraphModel.ValueAt(emitter, "update", "collision", "mode"), out var cm) ? cm : string.Empty;
            case VfxNodeKind.Output:
                var list = new List<string>(2);
                if (JsonNodeHelpers.TryGetString(VfxGraphModel.ValueAt(emitter, "render", "mode"), out var rm)) list.Add(rm);
                if (JsonNodeHelpers.TryGetString(VfxGraphModel.ValueAt(emitter, "render", "blend"), out var bm)) list.Add(bm);
                return string.Join(" · ", list);
            default:
                return string.Empty;
        }
    }

    private UiNode BuildCard(BuildContext ctx, VfxGraphNode node, JsonObject emitter, VfxView v, HashSet<string> linked)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var z = v.Zoom;
        var screen = VfxGraphModel.ToScreen(v, PositionOf(node.Id));
        var selected = _selection.Contains(node.Id, StringComparer.Ordinal);
        var showWords = z >= 0.5;
        var iconSz = ScaledIconSize(z);
        var title = msg.Get("vfxNodes", node.Kind.ToKey());
        var rows = VfxGraphModel.PinRows(node);

        var headKids = new List<UiNode>(2);
        if (iconSz is { } isz)
            headKids.Add(EditorControls.IconNode("icon", IconFor(node.Kind), isz, new UiStyle { Color = t.Color.Text.Secondary }));
        if (showWords)
            headKids.Add(new UiNode { Key = "title", Text = ScaledText(t, false, title, z) });

        var cardKids = new List<UiNode>
        {
            new()
            {
                Key = "head",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0.0,
                    Top = 0.0,
                    Width = Math.Round(VfxGraphModel.NodeWidth * z),
                    Height = Math.Round(VfxGraphModel.HeaderHeight * z),
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 6.0 * z,
                    Padding = Edges.Symmetric(0.0, 10.0 * z),
                    Color = t.Color.Text.Primary,
                    Overflow = OverflowMode.Clip,
                },
                Children = headKids,
            },
            new()
            {
                Key = "rule",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0.0,
                    Top = Math.Round(VfxGraphModel.HeaderHeight * z),
                    Width = Math.Round(VfxGraphModel.NodeWidth * z),
                    Height = t.Stroke.Hairline,
                    Background = t.Color.Border.Subtle,
                },
            },
        };

        for (var row = 0; row < rows; row++)
        {
            VfxPinInfo? inPin = null;
            VfxPinInfo? outPin = null;
            foreach (var p in node.Pins)
            {
                if (p.Row != row) continue;
                if (p.Direction == VfxPinDirection.In) inPin = p;
                else outPin = p;
            }
            cardKids.Add(new UiNode
            {
                Key = string.Create(CultureInfo.InvariantCulture, $"row:{row}"),
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0.0,
                    Top = Math.Round((VfxGraphModel.HeaderHeight + row * VfxGraphModel.RowHeight) * z),
                    Width = Math.Round(VfxGraphModel.NodeWidth * z),
                    Height = Math.Round(VfxGraphModel.RowHeight * z),
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.SpaceBetween,
                    Padding = Edges.Symmetric(0.0, 12.0 * z),
                    Color = t.Color.Text.Secondary,
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "in",
                        Text = inPin is not null && showWords ? ScaledText(t, true, msg.Get("vfxPins", inPin.Pin), z) : null,
                    },
                    new UiNode
                    {
                        Key = "out",
                        Text = outPin is not null && showWords ? ScaledText(t, true, msg.Get("vfxPins", outPin.Pin), z) : null,
                    },
                ],
            });
        }

        if (showWords)
        {
            cardKids.Add(new UiNode
            {
                Key = "summary",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = Math.Round(10.0 * z),
                    Top = Math.Round((VfxGraphModel.HeaderHeight + rows * VfxGraphModel.RowHeight) * z),
                    Color = t.Color.Text.Tertiary,
                },
                Text = ScaledText(t, true, NodeSummary(node, emitter, ctx), z, verbatim: true),
            });
        }

        foreach (var pin in node.Pins)
        {
            var pinId = $"{pin.Node}.{pin.Pin}";
            var on = linked.Contains(pinId);
            var hot = string.Equals(_hoverPin, pinId, StringComparison.Ordinal);
            var d = Math.Round((hot ? 10.0 : 8.0) * Math.Max(z, 0.75));
            var pp = VfxGraphModel.PinPoint(default, pin);
            var color = PinTypeColor(t, pin.Type);
            cardKids.Add(new UiNode
            {
                Key = $"pin:{pin.Pin}",
                Name = msg.Get("vfxPins", pin.Pin),
                States = new UiStates { Checked = on ? UiCheckedState.Checked : UiCheckedState.Unchecked },
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = Math.Round(pp.X * z - d / 2.0),
                    Top = Math.Round(pp.Y * z - d / 2.0),
                    Width = d,
                    Height = d,
                    Radius = d / 2.0,
                    Background = on ? color : t.Color.Surface.Raised,
                    Border = new UiBorder(Math.Max(1.0, 1.5 * Math.Min(z, 1.0)), color),
                },
            });
        }

        return new UiNode
        {
            Key = $"node:{node.Id}",
            Role = UiRole.Group,
            Name = title,
            PointerEvents = UiPointerEvents.None,
            States = new UiStates { Selected = selected },
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = Math.Round(screen.X),
                Top = Math.Round(screen.Y),
                Width = Math.Round(VfxGraphModel.NodeWidth * z),
                Height = Math.Round(VfxGraphModel.NodeHeight(node) * z),
                Radius = Math.Max(2.0, t.Radius.Md * z),
                Background = t.Color.Surface.Raised,
                Border = selected
                    ? new UiBorder(t.Stroke.Focus, t.Color.Accent.Base)
                    : new UiBorder(t.Stroke.Hairline, t.Color.Border.Subtle),
                Shadows = t.ElevationShadows(ElevationLevel.Low),
            },
            Children = cardKids,
        };
    }

    private UiNode BuildCanvas(BuildContext ctx, JsonObject doc)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var v = CurrentView();
        var c = CanvasBox();
        var width = c?.Width ?? 0.0;
        var height = c?.Height ?? 0.0;
        _drawnFor = SizeOf(c);

        var graph = VfxGraphModel.BuildGraph(doc);
        var allEmitters = VfxGraphModel.EmittersOf(doc);
        var curves = BuildCurves(graph.Nodes, graph.Wires, v);
        var linked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in graph.Wires)
        {
            linked.Add($"{w.From.Node}.{w.From.Pin}");
            linked.Add(w.Id);
        }

        var strokes = BuildGrid(t, v, width, height);
        var detachingWire = _gesture is ConnectGesture { Detach: { } di }
            ? string.Create(CultureInfo.InvariantCulture, $"{di}:spawn.trigger")
            : null;
        foreach (var sc in curves)
        {
            if (detachingWire is not null && string.Equals(sc.Id, detachingWire, StringComparison.Ordinal))
                continue;
            var isSel = string.Equals(sc.Id, _selectedWire, StringComparison.Ordinal);
            strokes.Add(new UiVectorStroke(
                ToTuples(sc.Points),
                Width: isSel ? 3.0 : 2.0,
                Color: isSel ? t.Color.Accent.Base : PinTypeColor(t, sc.Wire.Type),
                Curve: UiStrokeCurve.Quadratic));
        }

        if (_gesture is ConnectGesture cg)
        {
            var srcNode = graph.Nodes.FirstOrDefault(n => string.Equals(n.Id, cg.From.Node, StringComparison.Ordinal));
            if (srcNode is not null)
            {
                var a = VfxGraphModel.ToScreen(v, VfxGraphModel.PinPoint(PositionOf(srcNode.Id), cg.From));
                var targetPin = VfxGraphModel.PinAt(graph.Nodes, PositionOf, VfxGraphModel.ToGraph(v, cg.At), PinHitPx / v.Zoom);
                var baseDoc = cg.Detach is { } det ? VfxGraphModel.Disconnect(doc, det) : doc;
                var refused = targetPin is not null && targetPin != cg.From && VfxGraphModel.ConnectProblem(baseDoc, cg.From, targetPin) is not null;
                var (fromPt, toPt) = cg.From.Direction == VfxPinDirection.Out ? (a, cg.At) : (cg.At, a);
                strokes.Add(new UiVectorStroke(
                    ToTuples(VfxGraphModel.WireCurve(fromPt, toPt)),
                    Width: 2.0,
                    Color: refused ? t.Color.Status.Danger : PinTypeColor(t, cg.From.Type),
                    Curve: UiStrokeCurve.Quadratic));
            }
        }

        var children = new List<UiNode>(graph.Nodes.Length + 4);
        foreach (var node in graph.Nodes)
        {
            var emitter = node.Emitter >= 0 && node.Emitter < allEmitters.Length ? allEmitters[node.Emitter] : new JsonObject();
            if (node.Kind == VfxNodeKind.Spawn && v.Zoom >= 0.5)
            {
                var sp = VfxGraphModel.ToScreen(v, PositionOf(node.Id));
                var emitterName = JsonNodeHelpers.TryGetString(emitter["name"], out var en) ? en : string.Empty;
                children.Add(new UiNode
                {
                    Key = string.Create(CultureInfo.InvariantCulture, $"lane:{node.Emitter}"),
                    PointerEvents = UiPointerEvents.None,
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = Math.Round(sp.X),
                        Top = Math.Round(sp.Y - 20.0 * v.Zoom),
                        Color = t.Color.Text.Tertiary,
                    },
                    Text = ScaledText(t, true, emitterName, v.Zoom, verbatim: true),
                });
            }
            children.Add(BuildCard(ctx, node, emitter, v, linked));
        }

        if (_gesture is BoxGesture { Moved: true } bg)
        {
            children.Add(new UiNode
            {
                Key = "marquee",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = Math.Min(bg.Start.X, bg.At.X),
                    Top = Math.Min(bg.Start.Y, bg.At.Y),
                    Width = Math.Abs(bg.At.X - bg.Start.X),
                    Height = Math.Abs(bg.At.Y - bg.Start.Y),
                    Background = t.Color.Accent.Muted,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Accent.Base),
                },
            });
        }

        var path = _open?.Path ?? string.Empty;
        var name = _options.Assets.NameOf(path);
        var assetId = _options.Assets.IdOf(path);
        var tipData = assetId is not null ? new[] { path, assetId } : new[] { path };
        var openTip = ctx.CommandTooltip("vfx.open") with { Data = tipData };

        var toolGroups = new List<UiNode>(3)
        {
            EditorControls.ChromeGroup(t, "asset", msg.Get(I18nKeys.PanelsVfxGraph),
            [
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "open",
                    Tooltip: openTip,
                    OnClick: () => _options.Run("vfx.open", CommandSource.Button),
                    Name: msg.Format(I18nKeys.AssetsTyped, ("name", name), ("type", _options.Assets.LookOf(VfxKind, t).Label)),
                    Icon: IconName.Vfx,
                    Label: name,
                    Verbatim: true,
                    Chevron: true)),
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "add",
                    Tooltip: ctx.CommandTooltip("vfx.add-node"),
                    OnClick: () =>
                    {
                        _placeAt = null;
                        _options.Run("vfx.add-node", CommandSource.Button);
                    },
                    Icon: IconName.Add)),
            ]),
            EditorControls.ChromeGroup(t, "view", msg.Get(I18nKeys.VfxZoom),
            [
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "frame",
                    Tooltip: ctx.CommandTooltip("vfx.frame-all"),
                    OnClick: FrameAll,
                    Icon: IconName.FrameSelection)),
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "zoom",
                    Tooltip: new UiTooltip(msg.Get(I18nKeys.VfxZoom), Description: msg.Get(I18nKeys.VfxZoomHint)),
                    OnClick: () => SetView(VfxGraphModel.ZoomAt(v, new VfxVec2(width / 2.0, height / 2.0), 1.0 / v.Zoom)),
                    Label: ctx.Formatters.Percent(v.Zoom),
                    Verbatim: true)),
            ]),
        };

        if (_target is ParticleTarget { EffectPath: { } entityPath } &&
            !string.Equals(entityPath, path, StringComparison.Ordinal))
        {
            var entityVfxName = _options.Assets.NameOf(entityPath);
            toolGroups.Add(EditorControls.ChromeGroup(t, "entity", msg.Get(I18nKeys.VfxSwitchToEntity),
            [
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "entity-effect",
                    Tooltip: new UiTooltip(msg.Get(I18nKeys.VfxSwitchToEntity), Data: [entityPath]),
                    OnClick: () => OpenAsset(entityPath),
                    Icon: IconName.Vfx,
                    Label: entityVfxName,
                    Verbatim: true)),
            ]));
        }

        children.Add(new UiNode
        {
            Key = "tools",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = 8.0,
                Top = 8.0,
                FlexDirection = FlexDirection.Row,
                Gap = 4.0,
            },
            Children = toolGroups,
        });

        return new UiNode
        {
            Key = CanvasKey,
            Role = UiRole.Group,
            Name = msg.Get(I18nKeys.PanelsVfxGraph),
            Focusable = true,
            DefaultFocus = true,
            VectorPaths = strokes,
            Style = new UiStyle
            {
                Position = PositionMode.Relative,
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinWidth = 0.0,
                MinHeight = 0.0,
                Overflow = OverflowMode.Clip,
                Background = t.Color.Surface.Input,
            },
            Variants = new UiVariants
            {
                FocusVisible = new UiPaintStyle { Outline = new UiOutline(t.Stroke.Focus, -t.Stroke.Focus, t.Color.Focus.Ring) },
            },
            Children = children,
            OnPointerDown = e => HandlePointerDown(e, doc),
            OnDrag = HandleDrag,
            OnPointerUp = _ => HandlePointerUp(doc),
            OnPointerCancel = () =>
            {
                if (_gesture is MoveGesture mg && _open is not null)
                {
                    var map = PlacesOf(_open.Path);
                    foreach (var (id, p) in mg.Starts) map[id] = p;
                }
                _gesture = null;
                Bump();
            },
            OnPointerMove = e =>
            {
                var pt = LocalPoint(e.X, e.Y);
                _pointer = pt;
                if (_gesture is not null) return;
                var cur = CurrentView();
                var pin = VfxGraphModel.PinAt(VfxGraphModel.BuildGraph(doc).Nodes, PositionOf, VfxGraphModel.ToGraph(cur, pt), PinHitPx / cur.Zoom);
                var pid = pin is null ? null : $"{pin.Node}.{pin.Pin}";
                if (string.Equals(pid, _hoverPin, StringComparison.Ordinal)) return;
                _hoverPin = pid;
                Bump();
            },
            OnPointerLeave = () =>
            {
                _pointer = null;
                if (_hoverPin is null) return;
                _hoverPin = null;
                Bump();
            },
            OnRightClick = e =>
            {
                if (!string.Equals(e.PressedId, e.NodeId, StringComparison.Ordinal)) return;
                _placeAt = VfxGraphModel.ToGraph(CurrentView(), LocalPoint(e.X, e.Y));
                _options.Run("vfx.add-node", CommandSource.ContextMenu);
            },
            OnWheel = e =>
            {
                e.Stop();
                var cur = CurrentView();
                if ((e.Modifiers & InputModifier.Control) != 0)
                {
                    SetView(VfxGraphModel.ZoomAt(cur, LocalPoint(e.X, e.Y), Math.Pow(1.1, -e.Dy)));
                }
                else
                {
                    var step = 3.0 * t.Size.Row;
                    var (dx, dy) = (e.Modifiers & InputModifier.Shift) != 0 ? (e.Dy, 0.0) : (e.Dx, e.Dy);
                    SetView(cur with { X = cur.X - dx * step, Y = cur.Y - dy * step });
                }
            },
            OnKeyDown = e =>
            {
                if (e.Chord == "Tab")
                {
                    e.Stop();
                    _placeAt = _pointer is { } p ? VfxGraphModel.ToGraph(CurrentView(), p) : null;
                    _options.Run("vfx.add-node", CommandSource.Key);
                }
                if (e.Chord == "Space") e.Stop();
            },
        };
    }

    private void HandlePointerDown(UiPointerEvent e, JsonObject doc)
    {
        if (!string.Equals(e.PressedId, e.NodeId, StringComparison.Ordinal)) return;
        var s = _options.Surface();
        s?.Focus(e.NodeId, UiInputModality.Pointer);
        var p = LocalPoint(e.X, e.Y);
        _pointer = p;
        var space = s?.State.PressedKeys.Contains("Space") == true;
        var altShift = (e.Modifiers & (InputModifier.Alt | InputModifier.Shift)) == (InputModifier.Alt | InputModifier.Shift);
        if (e.Button == 1 || (e.Button == 0 && (space || altShift)))
        {
            _gesture = new PanGesture();
            return;
        }
        if (e.Button != 0) return;

        var v = CurrentView();
        var graph = VfxGraphModel.BuildGraph(doc);
        var gp = VfxGraphModel.ToGraph(v, p);

        var pin = VfxGraphModel.PinAt(graph.Nodes, PositionOf, gp, PinHitPx / v.Zoom);
        if (pin is not null)
        {
            var wireId = $"{pin.Node}.{pin.Pin}";
            var incoming = pin.Direction == VfxPinDirection.In
                ? graph.Wires.FirstOrDefault(w => string.Equals(w.Id, wireId, StringComparison.Ordinal))
                : null;
            VfxPinInfo? sourcePin = null;
            if (incoming is { Type: VfxPinType.Event })
            {
                sourcePin = graph.Nodes
                    .FirstOrDefault(n => string.Equals(n.Id, incoming.From.Node, StringComparison.Ordinal))
                    ?.Pins.FirstOrDefault(q => string.Equals(q.Pin, incoming.From.Pin, StringComparison.Ordinal));
            }
            _gesture = sourcePin is not null
                ? new ConnectGesture(sourcePin, VfxGraphModel.EmitterOf(pin.Node), p)
                : new ConnectGesture(pin, null, p);
            Bump();
            return;
        }

        var node = VfxGraphModel.NodeAt(graph.Nodes, PositionOf, gp);
        if (node is not null)
        {
            _selectedWire = null;
            var hasMod = (e.Modifiers & (InputModifier.Shift | InputModifier.Control)) != 0;
            _selection = _selection.Contains(node.Id, StringComparer.Ordinal) && !hasMod
                ? SelectionOps.Of(_selection.Ids, node.Id, StringComparer.Ordinal)
                : SelectionOps.Clicked(_selection, node.Id, e.Modifiers, StringComparer.Ordinal);
            var starts = new Dictionary<string, VfxVec2>(_selection.Ids.Length, StringComparer.Ordinal);
            foreach (var id in _selection.Ids) starts[id] = PositionOf(id);
            var before = _open is not null
                ? new Dictionary<string, VfxVec2>(PlacesOf(_open.Path), StringComparer.Ordinal)
                : new Dictionary<string, VfxVec2>(StringComparer.Ordinal);
            _gesture = new MoveGesture(gp, starts, before);
            Bump();
            return;
        }

        var hitWire = VfxGraphModel.WireAt(
            BuildCurves(graph.Nodes, graph.Wires, v).Select(static sc => (sc.Id, (IReadOnlyList<VfxVec2>)sc.Points)),
            p,
            WireHitPx);
        if (hitWire is not null)
        {
            _selectedWire = hitWire;
            _selection = Selection<string>.Empty;
            Bump();
            return;
        }

        _gesture = new BoxGesture(p, e.Modifiers);
    }

    private void HandleDrag(UiDragEvent e)
    {
        if (_gesture is null || _open is null) return;
        var p = LocalPoint(e.X, e.Y);
        _pointer = p;
        var v = CurrentView();
        switch (_gesture)
        {
            case PanGesture:
                SetView(v with { X = v.X + e.Dx, Y = v.Y + e.Dy });
                return;
            case MoveGesture mg:
                var gp = VfxGraphModel.ToGraph(v, p);
                var map = PlacesOf(_open.Path);
                foreach (var (id, startPos) in mg.Starts)
                    map[id] = new VfxVec2(Math.Round(startPos.X + gp.X - mg.Start.X), Math.Round(startPos.Y + gp.Y - mg.Start.Y));
                mg.Moved = true;
                break;
            case BoxGesture bg:
                bg.At = p;
                bg.Moved = bg.Moved || double.Hypot(p.X - bg.Start.X, p.Y - bg.Start.Y) > 4.0;
                break;
            case ConnectGesture cg:
                cg.At = p;
                break;
        }
        Bump();
    }

    private void HandlePointerUp(JsonObject doc)
    {
        var g = _gesture;
        _gesture = null;
        if (g is null) return;
        var v = CurrentView();
        var graph = VfxGraphModel.BuildGraph(doc);

        if (g is MoveGesture { Moved: true } mg && _open is not null)
        {
            var path = _open.Path;
            var after = new Dictionary<string, VfxVec2>(PlacesOf(path), StringComparer.Ordinal);
            ShowPlaces(path, after);
            EditorAsync.Track(_options.Main.Undo.GroupAsync(
                static m => m.Get(I18nKeys.VfxMoveNodes),
                group =>
                {
                    group.Record(UndoWrite.FromAction(new DelegateUndoAction(
                        undo: () => { ShowPlaces(path, mg.Before); return Task.CompletedTask; },
                        redo: () => { ShowPlaces(path, after); return Task.CompletedTask; })));
                    return Task.CompletedTask;
                }), "vfx.move_nodes");
        }
        else if (g is BoxGesture bg)
        {
            if (bg.Moved)
            {
                var p0 = VfxGraphModel.ToGraph(v, bg.Start);
                var p1 = VfxGraphModel.ToGraph(v, bg.At);
                var hit = VfxGraphModel.NodesIn(graph.Nodes, PositionOf, p0.X, p0.Y, p1.X, p1.Y);
                _selection = SelectionOps.Boxed(_selection, hit, bg.Modifiers, StringComparer.Ordinal);
                _selectedWire = null;
            }
            else if ((bg.Modifiers & (InputModifier.Shift | InputModifier.Control)) == 0)
            {
                _selection = Selection<string>.Empty;
                _selectedWire = null;
            }
        }
        else if (g is ConnectGesture cg && _open is not null)
        {
            var target = VfxGraphModel.PinAt(graph.Nodes, PositionOf, VfxGraphModel.ToGraph(v, cg.At), PinHitPx / v.Zoom);
            var back = cg.Detach is { } det &&
                target is not null &&
                string.Equals(target.Node, string.Create(CultureInfo.InvariantCulture, $"{det}:spawn"), StringComparison.Ordinal) &&
                string.Equals(target.Pin, "trigger", StringComparison.Ordinal);
            if (target is not null && target != cg.From && !back)
            {
                var baseDoc = cg.Detach is { } dIdx ? VfxGraphModel.Disconnect(doc, dIdx) : doc;
                var problem = VfxGraphModel.ConnectProblem(baseDoc, cg.From, target);
                if (problem is { } prob)
                {
                    var key = ProblemKey(prob);
                    _options.Status(m => m.Get("vfx", key));
                }
                else
                {
                    var openDoc = _open;
                    var connectedDoc = VfxGraphModel.Connect(baseDoc, cg.From, target);
                    EditorAsync.Track(_options.Main.Undo.GroupAsync(
                        static m => m.Get(I18nKeys.VfxConnect),
                        group => openDoc.CommitAsync(connectedDoc, group)), "vfx.connect");
                }
            }
            else if (target is null && cg.Detach is { } dIdx2)
            {
                var openDoc = _open;
                var disconnectedDoc = VfxGraphModel.Disconnect(doc, dIdx2);
                EditorAsync.Track(_options.Main.Undo.GroupAsync(
                    static m => m.Get(I18nKeys.VfxDisconnect),
                    group => openDoc.CommitAsync(disconnectedDoc, group)), "vfx.disconnect");
            }
        }
        Bump();
    }

    // ---- Sidebar field editing ----

    private JsonArray ItemsOf(int emitterIndex, string[] path)
    {
        var file = _open?.File;
        if (file is null) return [];
        var emitters = VfxGraphModel.EmittersOf(file);
        if (emitterIndex < 0 || emitterIndex >= emitters.Length) return [];
        return VfxGraphModel.ValueAt(emitters[emitterIndex], path) as JsonArray ?? [];
    }

    private JsonNode? ReadSlot(FieldSlot slot)
    {
        var file = _open?.File;
        if (file is null) return slot.Param.Fallback?.Invoke();
        JsonNode? from;
        if (slot.List is { } listRef)
        {
            var items = ItemsOf(slot.EmitterIndex, listRef.Path);
            from = listRef.Index >= 0 && listRef.Index < items.Count ? items[listRef.Index] : null;
        }
        else
        {
            var emitters = VfxGraphModel.EmittersOf(file);
            from = slot.EmitterIndex >= 0 && slot.EmitterIndex < emitters.Length ? emitters[slot.EmitterIndex] : null;
        }

        JsonNode? val;
        if (from is JsonArray arr && int.TryParse(slot.Param.Path[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
        {
            if (slot.Param.Kind == ParamKind.Color)
            {
                var slice = new JsonArray();
                for (var k = 0; k < 4; k++)
                    slice.Add(idx + k < arr.Count ? arr[idx + k]?.DeepClone() : JsonValue.Create(1.0));
                val = slice;
            }
            else
            {
                val = idx >= 0 && idx < arr.Count ? arr[idx] : null;
            }
        }
        else
        {
            val = VfxGraphModel.ValueAt(from, slot.Param.Path);
        }

        return val ?? slot.Param.Fallback?.Invoke();
    }

    private JsonObject WriteSlot(FieldSlot slot, JsonNode? value)
    {
        var doc = _open?.File ?? new JsonObject();
        if (slot.List is not { } listRef)
            return VfxGraphModel.WithParam(doc, slot.EmitterIndex, slot.Param.Path, value);

        var items = ItemsOf(slot.EmitterIndex, listRef.Path);
        var nextItems = new JsonArray();
        var hasIndex = int.TryParse(slot.Param.Path[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var elemIdx);
        for (var j = 0; j < items.Count; j++)
        {
            var item = items[j];
            if (j != listRef.Index)
            {
                nextItems.Add(item?.DeepClone());
                continue;
            }
            if (item is JsonArray tuple && hasIndex)
            {
                var width = slot.Param.Kind == ParamKind.Color ? 4 : 1;
                var rebuilt = new JsonArray();
                for (var k = 0; k < elemIdx && k < tuple.Count; k++)
                    rebuilt.Add(tuple[k]?.DeepClone());
                if (width == 4 && value is JsonArray colorArr)
                {
                    for (var k = 0; k < 4; k++)
                        rebuilt.Add(k < colorArr.Count ? colorArr[k]?.DeepClone() : JsonValue.Create(1.0));
                }
                else
                {
                    rebuilt.Add(value?.DeepClone());
                }
                for (var k = elemIdx + width; k < tuple.Count; k++)
                    rebuilt.Add(tuple[k]?.DeepClone());
                nextItems.Add((JsonNode)rebuilt);
            }
            else
            {
                var obj = item is JsonObject io ? (JsonObject)io.DeepClone() : new JsonObject();
                obj[slot.Param.Path[0]] = value?.DeepClone();
                nextItems.Add((JsonNode)obj);
            }
        }
        return VfxGraphModel.WithParam(doc, slot.EmitterIndex, listRef.Path, nextItems);
    }

    private static double ReadDouble(JsonNode? node, double fallback = 0.0) =>
        JsonNodeHelpers.TryGetDouble(node, out var d) ? d : fallback;

    private static double[] ReadVector(JsonNode? node, int size)
    {
        var res = new double[size];
        if (node is JsonArray arr)
        {
            for (var i = 0; i < Math.Min(size, arr.Count); i++)
                res[i] = ReadDouble(arr[i]);
        }
        return res;
    }

    private static UiColor ReadColor(JsonNode? node)
    {
        if (node is JsonArray arr)
        {
            var r = arr.Count > 0 ? (float)ReadDouble(arr[0], 1.0) : 1f;
            var g = arr.Count > 1 ? (float)ReadDouble(arr[1], 1.0) : 1f;
            var b = arr.Count > 2 ? (float)ReadDouble(arr[2], 1.0) : 1f;
            var a = arr.Count > 3 ? (float)ReadDouble(arr[3], 1.0) : 1f;
            return new UiColor(r, g, b, a);
        }
        return UiColor.White;
    }

    private UiNode BuildField(BuildContext ctx, FieldSlot slot)
    {
        var param = slot.Param;
        if (param.Kind == ParamKind.List) return BuildListField(ctx, slot);

        var label = ctx.Messages.Get("vfxParams", param.Key);
        var where = slot.List is { } lr
            ? string.Create(CultureInfo.InvariantCulture, $"{string.Join('.', lr.Path)}.{lr.Index}.{string.Join('.', param.Path)}")
            : string.Join('.', param.Path);
        var key = string.Create(CultureInfo.InvariantCulture, $"vfx/{slot.EmitterIndex}/{where}");
        var raw = ReadSlot(slot);
        UndoLabel undoLabel = m => m.Format(I18nKeys.InspectorChange, ("field", m.Get("vfxParams", param.Key)));
        var fields = _options.Fields;

        switch (param.Kind)
        {
            case ParamKind.Number:
                return fields.Number(ctx, new NumberFieldSpec(
                    Key: key,
                    Label: label,
                    Value: ReadDouble(raw),
                    Number: param.Number,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        key,
                        () => ReadDouble(ReadSlot(slot)),
                        v => WriteSlot(slot, param.Number?.Integer == true
                            ? JsonValue.Create((long)Math.Round(v))
                            : JsonValue.Create(v)),
                        undoLabel,
                        e), "vfx.edit_number")));

            case ParamKind.Vector:
                var size = param.Size;
                var vec = ReadVector(raw, size);
                return fields.Vector(ctx, new VectorFieldSpec(
                    Key: key,
                    Label: label,
                    Values: vec.Select(FieldValue<double>.Of).ToArray(),
                    Number: param.Number,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        key,
                        () => ReadVector(ReadSlot(slot), size),
                        v => WriteSlot(slot, MakeDoubleArray(v)),
                        undoLabel,
                        e), "vfx.edit_vector")));

            case ParamKind.Color:
                return fields.Color(ctx, new ColorFieldSpec(
                    Key: key,
                    Label: label,
                    Value: ReadColor(raw),
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        key,
                        () => ReadColor(ReadSlot(slot)),
                        c => WriteSlot(slot, MakeDoubleArray(c.R, c.G, c.B, c.A)),
                        undoLabel,
                        e), "vfx.edit_color")));

            case ParamKind.Toggle:
                var bVal = JsonNodeHelpers.TryGetBool(raw, out var bv) && bv;
                return fields.Checkbox(ctx, new FieldSpec<bool>(
                    Key: key,
                    Label: label,
                    Value: bVal,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        key,
                        () => JsonNodeHelpers.TryGetBool(ReadSlot(slot), out var cur) && cur,
                        v => WriteSlot(slot, JsonValue.Create(v)),
                        undoLabel,
                        e), "vfx.edit_bool")));

            case ParamKind.Choice:
                var cVal = JsonNodeHelpers.TryGetString(raw, out var cs) ? cs : string.Empty;
                var opts = (param.Options ?? []).Select(static o => new DropdownOption(o, o)).ToArray();
                return fields.Dropdown(ctx, new DropdownFieldSpec(
                    Key: key,
                    Label: label,
                    Value: cVal,
                    Options: opts,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        key,
                        () => JsonNodeHelpers.TryGetString(ReadSlot(slot), out var cur) ? cur : string.Empty,
                        v => WriteSlot(slot, JsonValue.Create(v)),
                        undoLabel,
                        e), "vfx.edit_choice")));

            case ParamKind.Text:
                var tVal = JsonNodeHelpers.TryGetString(raw, out var ts) ? ts : string.Empty;
                return fields.Text(ctx, new TextFieldSpec(
                    Key: key,
                    Label: label,
                    Value: tVal,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        key,
                        () => JsonNodeHelpers.TryGetString(ReadSlot(slot), out var cur) ? cur : string.Empty,
                        v => WriteSlot(slot, JsonValue.Create(v)),
                        undoLabel,
                        e), "vfx.edit_text")));

            case ParamKind.Asset:
                var assets = _options.Assets;
                var kind = param.AssetKind ?? string.Empty;
                var currentRef = JsonNodeHelpers.TryGetString(raw, out var rs) && rs.Length > 0 ? rs : null;
                var shownAsset = currentRef is null ? null : assets.Shown(currentRef);
                var look = assets.LookOf(kind, ctx.Tokens);
                void ApplyRef(FieldEdit<string?> e) => EditorAsync.Track(EditFieldAsync(
                    key,
                    () => JsonNodeHelpers.TryGetString(ReadSlot(slot), out var cur) && cur.Length > 0 ? cur : null,
                    v => WriteSlot(slot, JsonValue.Create(v ?? string.Empty)),
                    undoLabel,
                    e), "vfx.edit_asset");

                var node = fields.Asset(ctx, new AssetFieldSpec(
                    Key: key,
                    Label: label,
                    Value: FieldValue<string?>.Of(currentRef),
                    AssetKind: kind,
                    Look: look,
                    Asset: shownAsset,
                    OnPick: anchor => EditorAsync.Track(PickAssetForSlotAsync(kind, currentRef, anchor, ApplyRef), "vfx.pick_asset"),
                    OnEdit: ApplyRef,
                    OnPaste: text => EditorAsync.Track(PasteAssetForSlotAsync(kind, text, look.Label, ApplyRef), "vfx.paste_asset")));

                var entries = shownAsset is not null && currentRef is not null && _options.AssetMenuEntries is not null
                    ? _options.AssetMenuEntries(shownAsset, currentRef)
                    : [];
                return entries.Count > 0
                    ? node with { OnRightClick = e => _options.Menus.Context(entries, e.X, e.Y, e.Keyboard) }
                    : node;

            default:
                return new UiNode { Key = key };
        }
    }

    private async Task PickAssetForSlotAsync(string kind, string? currentRef, string anchor, Action<FieldEdit<string?>> apply)
    {
        var from = _registry?.CreateContext(CommandSource.Button, interactive: true);
        if (from is null) return;
        if (_options.PickAssetAsync is not null)
        {
            var (picked, chosen) = await _options.PickAssetAsync(from, kind, currentRef, anchor);
            if (picked) apply(new FieldEdit<string?>(FieldPhase.Set, _ => chosen ?? string.Empty));
            return;
        }
        await _options.Assets.PullAsync();
        var items = _options.Assets.Items(kind);
        var (ok, val) = await from.QuickPickAsync(new QuickPickSpec<JsonObject>(
            Placeholder: static m => m.Get(I18nKeys.VfxSearchAssets),
            Items: items,
            Anchor: anchor));
        if (ok && val is not null && JsonNodeHelpers.TryGetString(val["path"], out var path))
        {
            var nextRef = _options.Assets.RefOf(kind, path) ?? $"{kind}:{path}";
            apply(new FieldEdit<string?>(FieldPhase.Set, _ => nextRef));
        }
    }

    private async Task PasteAssetForSlotAsync(string kind, string text, string kindLabel, Action<FieldEdit<string?>> apply)
    {
        string? pasted;
        if (_options.RefFromTextAsync is not null)
        {
            pasted = await _options.RefFromTextAsync(kind, text);
        }
        else
        {
            var trimmed = text.Trim();
            var path = _options.Assets.PathOf(trimmed);
            pasted = path is not null && _options.Assets.AssetOf(path)?.Kind == kind
                ? _options.Assets.RefOf(kind, path) ?? $"{kind}:{path}"
                : null;
        }
        if (pasted is not null)
            apply(new FieldEdit<string?>(FieldPhase.Set, _ => pasted));
        else
            _options.Status(m => m.Format(I18nKeys.InspectorNoSuchAsset, ("type", kindLabel)));
    }

    private UiNode BuildListField(BuildContext ctx, FieldSlot slot)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var param = slot.Param;
        var list = param.List!;
        var items = ItemsOf(slot.EmitterIndex, param.Path);

        void WriteList(UndoLabel label, JsonArray next)
        {
            if (_open is not { HasFile: true } openDoc) return;
            var updated = VfxGraphModel.WithParam(openDoc.File!, slot.EmitterIndex, param.Path, next);
            EditorAsync.Track(_options.Main.Undo.GroupAsync(label, group => openDoc.CommitAsync(updated, group)), "vfx.edit_list");
        }

        UiNode ListButton(string key, IconName glyph, string name, Action press) =>
            EditorControls.IconButton(t, new IconButtonSpec(
                Key: key,
                Icon: glyph,
                Tooltip: new UiTooltip(name),
                Color: t.Color.Text.Tertiary,
                Size: t.Size.ControlSm,
                OnClick: _ => press()));

        UiNode Head(string key, UiText text, UiNode? tail, bool strong)
        {
            var kids = new List<UiNode>(2)
            {
                new() { Key = "label", Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0 }, Text = text },
            };
            if (tail is not null) kids.Add(tail);
            return new UiNode
            {
                Key = key,
                Style = new UiStyle
                {
                    Height = t.Size.FieldRow,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 4.0,
                    Padding = Edges.Symmetric(0.0, t.Size.Pad.Panel),
                    Color = strong ? t.Color.Text.Secondary : t.Color.Text.Tertiary,
                },
                Children = kids,
            };
        }

        var full = list.Max.HasValue && items.Count >= list.Max.Value;
        var addTail = full
            ? null
            : ListButton("add", IconName.Add, msg.Get("common", list.AddKey), () =>
            {
                var next = new JsonArray();
                foreach (var it in items) next.Add(it?.DeepClone());
                next.Add(list.Fresh(items.Count > 0 ? items[^1] : null));
                WriteList(m => m.Get("common", list.AddKey), next);
            });

        var children = new List<UiNode>(items.Count + 1)
        {
            Head("head", ScaledText(t, false, msg.Get("vfxParams", param.Key)), addTail, strong: true),
        };

        for (var at = 0; at < items.Count; at++)
        {
            var removeIndex = at;
            var itemKids = new List<UiNode>(list.Item.Count + 1)
            {
                Head(
                    "head",
                    ScaledText(t, true, msg.Format("vfx", list.ItemNameKey, ("n", at + 1))),
                    ListButton("remove", IconName.Remove, msg.Get("common", list.RemoveKey), () =>
                    {
                        var next = new JsonArray();
                        for (var j = 0; j < items.Count; j++)
                        {
                            if (j != removeIndex) next.Add(items[j]?.DeepClone());
                        }
                        WriteList(m => m.Get("common", list.RemoveKey), next);
                    }),
                    strong: false),
            };
            foreach (var subParam in list.Item)
                itemKids.Add(BuildField(ctx, new FieldSlot(slot.EmitterIndex, subParam, new SlotListRef(param.Path, at))));

            children.Add(new UiNode
            {
                Key = string.Create(CultureInfo.InvariantCulture, $"item-{at}"),
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Column,
                    Padding = new Edges(0.0, 0.0, 0.0, t.Size.Indent),
                },
                Children = itemKids,
            });
        }

        return new UiNode
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"vfx/{slot.EmitterIndex}/{string.Join('.', param.Path)}"),
            Style = new UiStyle { FlexDirection = FlexDirection.Column },
            Children = children,
        };
    }

    private UiNode? BuildSidebar(BuildContext ctx, JsonObject doc)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var id = _selection.Ids.Length == 1 ? _selection.Active : null;
        if (id is null) return null;
        var node = VfxGraphModel.BuildGraph(doc).Nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.Ordinal));
        if (node is null) return null;
        var emitters = VfxGraphModel.EmittersOf(doc);
        var emitter = node.Emitter >= 0 && node.Emitter < emitters.Length ? emitters[node.Emitter] : new JsonObject();
        var emitterName = JsonNodeHelpers.TryGetString(emitter["name"], out var en) ? en : string.Empty;

        var children = new List<UiNode>
        {
            new()
            {
                Key = "head",
                Style = new UiStyle
                {
                    Height = t.Size.Toolbar,
                    FlexShrink = 0.0,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 6.0,
                    Padding = Edges.Symmetric(0.0, t.Size.Pad.Panel),
                    Color = t.Color.Text.Primary,
                },
                Children =
                [
                    EditorControls.IconNode("icon", IconFor(node.Kind), t.Size.Icon, new UiStyle { Color = t.Color.Text.Secondary }),
                    new UiNode { Key = "title", Text = ScaledText(t, false, msg.Get("vfxNodes", node.Kind.ToKey())) },
                    new UiNode
                    {
                        Key = "emitter",
                        Style = new UiStyle { Color = t.Color.Text.Tertiary },
                        Text = ScaledText(t, false, emitterName, verbatim: true),
                    },
                ],
            },
        };

        foreach (var param in ParamsByKind[node.Kind])
        {
            if (param.When is null || param.When(emitter))
                children.Add(BuildField(ctx, new FieldSlot(node.Emitter, param)));
        }

        return new UiNode
        {
            Key = "vfx-node",
            Role = UiRole.Group,
            Name = msg.Get("vfxNodes", node.Kind.ToKey()),
            Style = new UiStyle
            {
                Width = SidebarWidth,
                FlexShrink = 0.0,
                FlexDirection = FlexDirection.Column,
                MinHeight = 0.0,
                Overflow = OverflowMode.Scroll,
                ScrollAxis = ScrollAxis.Y,
                Background = t.Color.Surface.Panel,
                Border = new UiBorder(new Sides(0.0, 0.0, 0.0, t.Stroke.Hairline), t.Color.Border.Subtle),
                Padding = new Edges(0.0, 0.0, t.Size.Pad.Panel, 0.0),
            },
            Children = children,
        };
    }

    private List<string> ProjectVfxPaths()
    {
        var items = _options.Assets.Items(VfxKind);
        var list = new List<string>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (JsonNodeHelpers.TryGetString(item.Value["path"], out var p) && p.Length > 0 && seen.Add(p))
                list.Add(p);
        }
        return list;
    }

    private void OpenAsset(string path)
    {
        if (_registry is not null)
            EditorAsync.Track(_registry.RunAsync("vfx.open", new JsonObject { ["path"] = path }, CommandSource.Button, interactive: false), "vfx.open");
        else
            Load(path);
    }

    private UiNode BuildAssetChipList(BuildContext ctx, string sectionKey, string heading, string itemKeyPrefix, IReadOnlyList<string> paths)
    {
        var t = ctx.Tokens;
        var chips = new List<UiNode>(paths.Count);
        foreach (var path in paths)
        {
            var p = path;
            var name = _options.Assets.NameOf(p);
            chips.Add(new UiNode
            {
                Key = $"{itemKeyPrefix}:{p}",
                Role = UiRole.Button,
                Name = name,
                Tooltip = new UiTooltip(name, Data: [p]),
                OnClick = _ => OpenAsset(p),
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 6.0,
                    Height = t.Size.Row,
                    Padding = Edges.Symmetric(0.0, 10.0),
                    Radius = t.Radius.Sm,
                    Background = t.Color.Surface.Raised,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Subtle),
                    Color = t.Color.Text.Secondary,
                    Cursor = "pointer",
                },
                Variants = new UiVariants
                {
                    Hover = new UiPaintStyle
                    {
                        Background = t.Color.State.Hover,
                        Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                        Color = t.Color.Text.Primary,
                    },
                    Press = new UiPaintStyle { Background = t.Color.State.Press, Color = t.Color.Text.Primary },
                    FocusVisible = EditorControls.FocusRing(t),
                },
                Children =
                [
                    EditorControls.IconNode("icon", IconName.Vfx, t.Size.IconSm),
                    new UiNode
                    {
                        Key = "name",
                        Text = new UiText(name, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true, MaxLines: 1),
                    },
                ],
            });
        }

        return new UiNode
        {
            Key = sectionKey,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                AlignItems = AlignItems.Center,
                Gap = 6.0,
                Width = DimensionValue.Percent(100),
            },
            Children =
            [
                new UiNode
                {
                    Key = "heading",
                    Style = new UiStyle { Color = t.Color.Text.Tertiary },
                    Text = new UiText(heading, EditorControls.TextStyleOf(t.Type.Caption)),
                },
                new UiNode
                {
                    Key = "items",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Row,
                        FlexWrap = FlexWrap.Wrap,
                        JustifyContent = JustifyContent.Center,
                        Gap = 6.0,
                        Width = DimensionValue.Percent(100),
                    },
                    Children = chips,
                },
            ],
        };
    }

    private UiNode BuildStartEmpty(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var allProjectPaths = ProjectVfxPaths();
        var existingSet = new HashSet<string>(allProjectPaths, StringComparer.Ordinal);
        var recentPaths = _recent
            .Where(p => existingSet.Contains(p) && _options.Assets.AssetOf(p) is not null)
            .Take(MaxRecent)
            .ToList();
        var recentSet = new HashSet<string>(recentPaths, StringComparer.Ordinal);
        var projectPaths = allProjectPaths
            .Where(p => !recentSet.Contains(p))
            .Take(MaxProjectAssets)
            .ToList();

        var unassignedEntity = _target is ParticleTarget { EffectPath: null };
        var canAssign = unassignedEntity && !_playing;
        var prompt = unassignedEntity
            ? msg.Get(I18nKeys.VfxNoEffectAssigned)
            : msg.Get(I18nKeys.VfxNoAsset);
        var newLabel = canAssign
            ? msg.Get(I18nKeys.VfxNewAndAssign)
            : msg.Get(I18nKeys.VfxNew);

        var actions = new List<UiNode>(2)
        {
            EditorControls.Button(t, new ButtonSpec(
                Key: "vfx.new",
                Label: newLabel,
                OnClick: _ => _options.Run("vfx.new", CommandSource.Button),
                Variant: ButtonVariant.Primary,
                Icon: IconName.Add,
                Tooltip: ctx.CommandTooltip("vfx.new"))),
            EditorControls.Button(t, new ButtonSpec(
                Key: "vfx.open",
                Label: msg.Get(I18nKeys.VfxOpenFromAssets),
                OnClick: _ => _options.Run("vfx.open", CommandSource.Button),
                Variant: ButtonVariant.Secondary,
                Icon: IconName.FolderOpen,
                Tooltip: ctx.CommandTooltip("vfx.open"))),
        };

        var columnKids = new List<UiNode>(4)
        {
            new()
            {
                Key = "message",
                Style = new UiStyle { Color = t.Color.Text.Secondary },
                Text = new UiText(prompt, EditorControls.TextStyleOf(t.Type.Body)),
            },
            new()
            {
                Key = "actions",
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    FlexWrap = FlexWrap.Wrap,
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Gap = 8.0,
                },
                Children = actions,
            },
        };

        if (recentPaths.Count > 0)
            columnKids.Add(BuildAssetChipList(ctx, "recent-vfx", msg.Get(I18nKeys.VfxRecent), "vfx-recent", recentPaths));
        if (projectPaths.Count > 0)
            columnKids.Add(BuildAssetChipList(ctx, "project-vfx", msg.Get(I18nKeys.VfxProjectAssets), "vfx-project", projectPaths));

        return new UiNode
        {
            Key = "vfx-empty",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                MinHeight = 0.0,
                FlexDirection = FlexDirection.Column,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Overflow = OverflowMode.Scroll,
                ScrollAxis = ScrollAxis.Y,
                Padding = t.Size.Pad.Panel,
            },
            Children =
            [
                new UiNode
                {
                    Key = "content",
                    Style = new UiStyle
                    {
                        FlexDirection = FlexDirection.Column,
                        AlignItems = AlignItems.Center,
                        Gap = 12.0,
                        MaxWidth = 640.0,
                        Width = DimensionValue.Percent(100),
                    },
                    Children = columnKids,
                },
            ],
        };
    }

    private UiNode BuildEmpty(BuildContext ctx, string message, bool showOpenLink, string? detail = null) =>
        EditorControls.EmptyState(
            ctx,
            "vfx-empty",
            message,
            detail: detail,
            detailVerbatim: detail is not null,
            actions: showOpenLink
                ? [EditorControls.CommandLink(ctx, "vfx.open", id => _options.Run(id, CommandSource.Button), ctx.Messages.Get(I18nKeys.VfxOpenFromAssets))]
                : null);

    private void FrameAll()
    {
        var c = CanvasBox();
        var doc = _open?.Doc;
        if (c is null || doc is null) return;
        SetView(VfxGraphModel.Framed(VfxGraphModel.BuildGraph(doc).Nodes, PositionOf, c.Width, c.Height));
    }

    private Dictionary<string, VfxVec2> PlacedPositions(JsonObject doc, JsonObject next)
    {
        var to = _placeAt;
        _placeAt = null;
        var shown = _open is not null
            ? new Dictionary<string, VfxVec2>(PlacesOf(_open.Path), StringComparer.Ordinal)
            : new Dictionary<string, VfxVec2>(StringComparer.Ordinal);
        if (to is not { } target) return shown;

        var beforeIds = new HashSet<string>(VfxGraphModel.BuildGraph(doc).Nodes.Select(static n => n.Id), StringComparer.Ordinal);
        var added = VfxGraphModel.BuildGraph(next).Nodes.Where(n => !beforeIds.Contains(n.Id)).ToArray();
        if (added.Length == 0) return shown;
        var origin = VfxGraphModel.AutoPosition(added[0].Id);
        foreach (var n in added)
        {
            var auto = VfxGraphModel.AutoPosition(n.Id);
            shown[n.Id] = new VfxVec2(Math.Round(target.X + auto.X - origin.X), Math.Round(target.Y + auto.Y - origin.Y));
        }
        return shown;
    }

    // ---- IEditorPanel & lifecycle ----

    /// <inheritdoc />
    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        _tokens = ctx.Tokens;
        var msg = ctx.Messages;
        if (_open is null)
            return BuildStartEmpty(ctx);
        var name = _options.Assets.NameOf(_open.Path);
        if (_open.Error is not null)
            return BuildEmpty(ctx, msg.Format(I18nKeys.VfxCantOpen, ("name", name)), showOpenLink: true, detail: _open.Error);
        if (_open.Doc is not { } doc)
            return BuildEmpty(ctx, msg.Format(I18nKeys.VfxOpening, ("name", name)), showOpenLink: false);

        var side = BuildSidebar(ctx, doc);
        var children = side is null
            ? new[] { BuildCanvas(ctx, doc) }
            : new[] { BuildCanvas(ctx, doc), side };

        return new UiNode
        {
            Key = PanelIds.VfxGraph,
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexDirection = FlexDirection.Row,
                MinWidth = 0.0,
                MinHeight = 0.0,
            },
            Children = children,
        };
    }

    /// <summary>Once per frame: tracks the active Particle System entity, refreshes the open document when idle, fits newly loaded assets, and redraws when resized.</summary>
    public void Frame()
    {
        var isPlaying = _options.Playing?.Invoke() ?? false;
        if (isPlaying != _playing)
        {
            _playing = isPlaying;
            Bump();
        }
        if (_options.Selection is not null)
        {
            var active = _options.Selection().Active;
            var key = string.Create(CultureInfo.InvariantCulture, $"{active}|{_options.Main.Undo.Position}|{isPlaying}");
            if (!string.Equals(key, _followed, StringComparison.Ordinal))
            {
                _followed = key;
                EditorAsync.Track(FollowAsync(active), "vfx.follow");
            }
        }
        if (_gesture is null) _open?.Frame();
        var c = CanvasBox();
        if (_open?.Doc is not null && !_views.ContainsKey(_open.Path) && c is not null && c.Width > 0.0)
            FrameAll();
        if (c is not null && !string.Equals(SizeOf(c), _drawnFor, StringComparison.Ordinal))
            Bump();
    }

    /// <summary>Snapshot exposed via <c>editor.state</c>.</summary>
    public EditorVfxState State() => new(
        Path: _open?.Path,
        Nodes: _open is { File: { } file }
            ? [.. VfxGraphModel.BuildGraph(file).Nodes.Select(static n => n.Id)]
            : []);

    // ---- Command registration (8 commands) ----

    private Func<MessageCatalog, string>? NeedsDoc() =>
        _open is { HasFile: true } ? null : static m => m.Get(I18nKeys.VfxRequiresAsset);

    private static bool IsErrorCode(Exception ex, string code) =>
        ex is IcicleError ie && string.Equals(ie.Code, code, StringComparison.Ordinal);

    /// <summary>Registers all eight <c>vfx.*</c> Editor commands.</summary>
    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;

        commands.Register(new EditorCommand(
            Id: "vfx.open",
            Title: static m => m.Get(I18nKeys.VfxOpen),
            Run: async (ctx, args) =>
            {
                var path = ((JsonObject)args!)["path"]!.GetValue<string>();
                if (commands.Get($"panel.focus.{PanelIds.VfxGraph}") is not null)
                    await commands.RunAsync($"panel.focus.{PanelIds.VfxGraph}", null, ctx.Source, interactive: false);
                Load(path);
                return null;
            })
        {
            Icon = IconName.Vfx,
            ParamsSchema = OpenArgsSchema,
            Ask = async ctx =>
            {
                await _options.Assets.PullAsync();
                var (picked, val) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.VfxSearchAssets),
                    Items: _options.Assets.Items(VfxKind),
                    ActiveId: _open?.Path));
                return picked && val is not null ? (true, (JsonNode)val) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "vfx.new",
            Title: static m => m.Get(I18nKeys.VfxNew),
            Run: async (ctx, args) =>
            {
                await _options.Assets.PullAsync();
                var obj = args as JsonObject;
                var rawName = JsonNodeHelpers.TryGetString(obj?["name"], out var n) ? n.Trim() : null;
                var rawFolder = JsonNodeHelpers.TryGetString(obj?["folder"], out var f) ? f.Trim().Trim('/') : null;
                var dir = !string.IsNullOrEmpty(rawFolder)
                    ? rawFolder
                    : (_options.AssetsDir?.Invoke()?.Trim().Trim('/') ?? string.Empty);
                var baseStem = !string.IsNullOrEmpty(rawName)
                    ? (AssetId.EndsIn(rawName, AssetSuffixes.Vfx) ? rawName[..^AssetSuffixes.Vfx.Length] : rawName)
                    : "new-vfx";
                var prefix = dir.Length == 0 ? baseStem : $"{dir}/{baseStem}";
                var toml = VfxGraphModel.ToToml(VfxGraphModel.DefaultDocument());
                var existing = new HashSet<string>(ProjectVfxPaths(), StringComparer.Ordinal);

                string? written = null;
                for (var i = 1; written is null && i < 100; i++)
                {
                    var candidate = i == 1
                        ? $"{prefix}{AssetSuffixes.Vfx}"
                        : string.Create(CultureInfo.InvariantCulture, $"{prefix}-{i}{AssetSuffixes.Vfx}");
                    if (existing.Contains(candidate)) continue;
                    try
                    {
                        await ctx.CallAsync(PanelCatalog.EditedApp, "asset.write", new JsonObject
                        {
                            ["path"] = candidate,
                            ["text"] = toml,
                            ["create"] = true,
                        });
                        written = candidate;
                    }
                    catch (Exception ex) when (IsErrorCode(ex, IcicleErrorCodes.Conflict))
                    {
                        // Name taken; try the next numeric suffix.
                    }
                }
                if (written is null)
                    throw new InvalidOperationException($"Every name like \"{prefix}{AssetSuffixes.Vfx}\" is taken.");

                if (_options.RelistAssets is not null) await _options.RelistAssets();
                else await _options.Assets.PullAsync();

                if (_target is ParticleTarget { EffectPath: null } pt && !(_options.Playing?.Invoke() ?? false))
                {
                    var effectRef = _options.Assets.RefOf(VfxKind, written) ?? $"{VfxKind}:{written}";
                    await ctx.CallAsync(_options.Main.Id, "world.apply", new JsonObject
                    {
                        ["ops"] = new JsonArray((JsonNode)new JsonObject
                        {
                            ["op"] = "mutate",
                            ["entity"] = pt.Entity.DeepClone(),
                            ["components"] = new JsonObject
                            {
                                [ParticleSystemComponent] = new JsonObject
                                {
                                    ["effect"] = effectRef,
                                },
                            },
                        }),
                    });
                    _followed = string.Empty;
                }

                if (commands.Get($"panel.focus.{PanelIds.VfxGraph}") is not null)
                    await commands.RunAsync($"panel.focus.{PanelIds.VfxGraph}", null, ctx.Source, interactive: false);
                Load(written);
                return new JsonObject { ["path"] = written };
            })
        {
            Icon = IconName.Add,
            ParamsSchema = NewArgsSchema,
        });

        commands.Register(new EditorCommand(
            Id: "vfx.add-node",
            Title: static m => m.Get(I18nKeys.VfxAddNode),
            Run: async (ctx, args) =>
            {
                if (_open is not { File: { } doc }) return null;
                var obj = (JsonObject)args!;
                var kind = obj["node"]!.GetValue<string>();
                var emitterIdx = JsonNodeHelpers.TryGetInt64(obj["emitter"], out var ei) ? (int)ei : 0;
                if (kind == "collision")
                {
                    var emitters = VfxGraphModel.EmittersOf(doc);
                    if (emitterIdx < 0 || emitterIdx >= emitters.Length)
                        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The asset has no emitter {emitterIdx}."));
                }
                var next = kind == "emitter"
                    ? VfxGraphModel.WithEmitter(doc)
                    : VfxGraphModel.WithCollision(doc, emitterIdx);
                await CommitMovedAsync(next, PlacedPositions(doc, next), ctx.Group);
                return null;
            })
        {
            Icon = IconName.Add,
            ParamsSchema = AddArgsSchema,
            Enabled = _ => NeedsDoc(),
            Ask = async ctx =>
            {
                var doc = _open?.File ?? new JsonObject();
                var emitters = VfxGraphModel.EmittersOf(doc);
                var nodes = VfxGraphModel.BuildGraph(doc).Nodes;
                var items = new List<QuickPickItem<JsonObject>>
                {
                    new(
                        Id: "emitter",
                        Value: new JsonObject { ["node"] = "emitter" },
                        Label: static m => m.Get(I18nKeys.VfxEmitter),
                        Icon: IconName.VfxSpawn),
                };
                for (var i = 0; i < emitters.Length; i++)
                {
                    var colId = string.Create(CultureInfo.InvariantCulture, $"{i}:collision");
                    if (nodes.Any(n => string.Equals(n.Id, colId, StringComparison.Ordinal))) continue;
                    var idx = i;
                    var emitterName = JsonNodeHelpers.TryGetString(emitters[i]["name"], out var en)
                        ? en
                        : i.ToString(CultureInfo.InvariantCulture);
                    items.Add(new QuickPickItem<JsonObject>(
                        Id: string.Create(CultureInfo.InvariantCulture, $"collision:{idx}"),
                        Value: new JsonObject { ["node"] = "collision", ["emitter"] = idx },
                        Label: m => m.Format(I18nKeys.VfxCollisionOf, ("emitter", emitterName)),
                        Icon: IconName.VfxCollision));
                }
                var (picked, val) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.VfxSearchNodes),
                    Items: items,
                    OnCancel: () => _placeAt = null));
                return picked && val is not null ? (true, (JsonNode)val) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "vfx.delete",
            Title: static m => m.Get(I18nKeys.VfxDelete),
            Run: async (ctx, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return null;
                var nodesArg = (args as JsonObject)?["nodes"] as JsonArray;
                if (nodesArg is null && _selectedWire is not null && _selectedWire.EndsWith(":spawn.trigger", StringComparison.Ordinal))
                {
                    var wire = _selectedWire;
                    _selectedWire = null;
                    await openDoc.CommitAsync(
                        VfxGraphModel.Disconnect(doc, VfxGraphModel.EmitterOf(wire)),
                        ctx.Group,
                        new CommitOptions(Rejects: true));
                    return null;
                }

                string[] ids;
                if (nodesArg is not null)
                {
                    var list = new List<string>(nodesArg.Count);
                    foreach (var item in nodesArg)
                    {
                        if (JsonNodeHelpers.TryGetString(item, out var s)) list.Add(s);
                    }
                    ids = [.. list];
                }
                else
                {
                    ids = [.. _selection.Ids];
                }

                if (!ids.Any(VfxGraphModel.IsDeletable))
                    throw new InvalidOperationException("Requires at least one deletable spawn or collision node.");

                var removed = VfxGraphModel.RemovedEmitters(doc, ids);
                var currentPlaces = PlacesOf(openDoc.Path);
                var reindexed = new Dictionary<string, VfxVec2>(StringComparer.Ordinal);
                foreach (var (nodeId, pos) in currentPlaces)
                {
                    var e = VfxGraphModel.EmitterOf(nodeId);
                    if (removed.Contains(e)) continue;
                    var below = 0;
                    foreach (var r in removed)
                    {
                        if (r < e) below++;
                    }
                    var colon = nodeId.IndexOf(':', StringComparison.Ordinal);
                    var suffix = colon < 0 ? string.Empty : nodeId[colon..];
                    reindexed[string.Create(CultureInfo.InvariantCulture, $"{e - below}{suffix}")] = pos;
                }
                _selection = Selection<string>.Empty;
                await CommitMovedAsync(VfxGraphModel.WithoutNodes(doc, ids), reindexed, ctx.Group);
                return null;
            })
        {
            Icon = IconName.Delete,
            ParamsSchema = DeleteArgsSchema,
            Enabled = ctx => NeedsDoc() ?? (
                !ctx.Interactive ||
                (_selectedWire is not null && _selectedWire.EndsWith(":spawn.trigger", StringComparison.Ordinal)) ||
                _selection.Ids.Any(VfxGraphModel.IsDeletable)
                    ? null
                    : static m => m.Get(I18nKeys.VfxRequiresDeletable)),
        });

        commands.Register(new EditorCommand(
            Id: "vfx.move-node",
            Title: static m => m.Get(I18nKeys.VfxMoveNodes),
            Run: (_, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return Task.FromResult<JsonNode?>(null);
                var obj = (JsonObject)args!;
                var nodeId = obj["node"]!.GetValue<string>();
                var x = ReadDouble(obj["x"]);
                var y = ReadDouble(obj["y"]);
                if (!VfxGraphModel.BuildGraph(doc).Nodes.Any(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal)))
                    throw new InvalidOperationException($"The VFX graph has no node \"{nodeId}\".");
                var next = new Dictionary<string, VfxVec2>(PlacesOf(openDoc.Path), StringComparer.Ordinal)
                {
                    [nodeId] = new VfxVec2(Math.Round(x), Math.Round(y)),
                };
                ShowPlaces(openDoc.Path, next);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = MoveNodeArgsSchema,
            Enabled = _ => NeedsDoc(),
        });

        commands.Register(new EditorCommand(
            Id: "vfx.connect",
            Title: static m => m.Get(I18nKeys.VfxConnect),
            Run: async (ctx, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return null;
                var obj = (JsonObject)args!;
                var fromId = obj["from"]!.GetValue<string>();
                var toId = obj["to"]!.GetValue<string>();
                var pins = new Dictionary<string, VfxPinInfo>(StringComparer.Ordinal);
                foreach (var n in VfxGraphModel.BuildGraph(doc).Nodes)
                {
                    foreach (var p in n.Pins) pins[$"{p.Node}.{p.Pin}"] = p;
                }
                if (!pins.TryGetValue(fromId, out var a))
                    throw new InvalidOperationException($"Unknown VFX pin \"{fromId}\".");
                if (!pins.TryGetValue(toId, out var b))
                    throw new InvalidOperationException($"Unknown VFX pin \"{toId}\".");
                var problem = VfxGraphModel.ConnectProblem(doc, a, b);
                if (problem is { } prob)
                    throw new InvalidOperationException($"Cannot connect \"{fromId}\" to \"{toId}\": {prob.ToString().ToLowerInvariant()}.");
                await openDoc.CommitAsync(VfxGraphModel.Connect(doc, a, b), ctx.Group, new CommitOptions(Rejects: true));
                return null;
            })
        {
            Palette = false,
            ParamsSchema = ConnectArgsSchema,
            Enabled = _ => NeedsDoc(),
        });

        commands.Register(new EditorCommand(
            Id: "vfx.disconnect",
            Title: static m => m.Get(I18nKeys.VfxDisconnect),
            Run: async (ctx, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return null;
                var emitterIdx = JsonNodeHelpers.TryGetInt64(((JsonObject)args!)["emitter"], out var ei) ? (int)ei : -1;
                var emitters = VfxGraphModel.EmittersOf(doc);
                if (emitterIdx < 0 || emitterIdx >= emitters.Length)
                    throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The asset has no emitter {emitterIdx}."));
                await openDoc.CommitAsync(VfxGraphModel.Disconnect(doc, emitterIdx), ctx.Group, new CommitOptions(Rejects: true));
                return null;
            })
        {
            Palette = false,
            ParamsSchema = DisconnectArgsSchema,
            Enabled = _ => NeedsDoc(),
        });

        commands.Register(new EditorCommand(
            Id: "vfx.frame-all",
            Title: static m => m.Get(I18nKeys.VfxFrameAll),
            Run: (_, _) =>
            {
                FrameAll();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.FrameSelection,
            Enabled = _ => NeedsDoc(),
        });
    }
}
