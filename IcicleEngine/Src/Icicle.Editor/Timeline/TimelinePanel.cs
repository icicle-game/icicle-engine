using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Timeline;

public sealed record TimelineOptions(
    AppSession Main,
    IAssetCatalogue Assets,
    AppSession Game,
    Func<Selection<string>> Selection,
    Func<bool> Playing,
    Func<UiSurface?> Surface,
    Action<EditorToast> Toast,
    Action Rebuild,
    Action RequestFrame,
    Func<Task>? RelistAssets = null,
    Func<string, Task<IReadOnlyList<string>>>? RefsOf = null,
    Func<IReadOnlyList<string>, IReadOnlyList<QuickPickItem<string>>>? RefItems = null);

/// <summary>
/// The Timeline Panel: displays the Active Entity's Animation Clip channels as virtualized tracks,
/// drives pose preview via <c>animation.preview</c> / <c>animation.clear_preview</c>, handles ruler
/// scrubbing, key selection/marquee/drag/snap, zoom/pan, Play Mode tracking, and undoable <c>.anim</c> edits.
/// </summary>
public sealed class TimelinePanel : IEditorPanel
{
    private const string BodyKey = "timeline-body";
    private const string RulerKey = "timeline-ruler";
    private const string TracksKey = "timeline-tracks";
    public const string ClipKind = "icicle.animationClip";
    private const string PlayerComponent = "icicle.AnimationPlayer";
    private const string InstanceComponent = "icicle.SceneInstance";
    private const string ChildOfComponent = "icicle.ChildOf";
    private const double NamesWidth = 180.0;
    private const double RulerHeight = 24.0;
    private const double KeyHitPx = 6.0;
    private const double DragThresholdPx = 4.0;
    private const int MaxPoseRetries = 120;

    private static readonly string[] TnumFeatures = ["tnum"];
    private static readonly JsonObject ClipArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject> { ["clip"] = JsonSchemaValidator.StringSchema() },
        required: ["clip"]);

    private static readonly JsonObject SeekArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject> { ["time"] = JsonSchemaValidator.NumberSchema() },
        required: ["time"]);

    private abstract record TargetState;
    private sealed record NoTarget : TargetState;
    private sealed record NoPlayerTarget(string Entity) : TargetState;
    private sealed record PlayerTarget(
        JsonNode Player,
        JsonNode? Instance,
        ImmutableArray<string> Slots,
        ImmutableArray<string> Clips,
        string? File) : TargetState;

    private abstract class GestureState;
    private sealed class ScrubGesture : GestureState;
    private sealed class KeysGesture(
        AssetDocument<ClipData> document,
        ClipData from,
        ImmutableArray<KeyRef> keys,
        double x) : GestureState
    {
        public AssetDocument<ClipData> Document { get; } = document;
        public ClipData From { get; } = from;
        public ImmutableArray<KeyRef> Keys { get; } = keys;
        public double X { get; } = x;
        public IUndoGesture? Group { get; set; }
    }
    private sealed class BoxGesture(double x, double y, ImmutableArray<KeyRef> baseKeys) : GestureState
    {
        public double X { get; } = x;
        public double Y { get; } = y;
        public ImmutableArray<KeyRef> Base { get; } = baseKeys;
        public double ToX { get; set; } = x;
        public double ToY { get; set; } = y;
    }

    private sealed record LaneBounds(double X, double Width);

    private readonly TimelineOptions _options;
    private readonly AssetDocuments<ClipData> _documents;
    private readonly HashSet<int> _rows = [];

    private EditorCommandRegistry? _registry;
    private TargetState _target = new NoTarget();
    private string _followed = string.Empty;
    private int _resolving;
    private string? _clip;
    private AssetDocument<ClipData>? _document;
    private ClipData? _seen;
    private double _time;
    private bool _playing;
    private bool _loop = true;
    private TimeView? _view;
    private ImmutableArray<KeyRef> _selected = [];
    private GestureState? _gesture;
    private bool _posed;
    private bool _poseDue;
    private bool _posing;
    private int _retries;
    private bool _reloading;
    private bool _checking;
    private bool _following;
    private int _version;
    private bool _lastFocused;
    private double _lastLaneX;
    private double _lastLaneWidth;
    private double _lastBodyX;
    private double _lastBodyY;

    public TimelinePanel(TimelineOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _documents = new AssetDocuments<ClipData>(new AssetDocumentsOptions<ClipData>(
            Main: options.Main,
            Kind: ClipKind,
            Extension: AssetSuffixes.Anim,
            Decode: DecodeClipAsync,
            NameOf: options.Assets.NameOf,
            Encode: EncodeClip,
            Toast: options.Toast,
            Rebuild: Bump,
            Given: reference =>
            {
                if (!string.Equals(reference, _clip, StringComparison.Ordinal)) return;
                _reloading = true;
                RequestPose();
            }));

        options.Assets.OnChanged(() =>
        {
            if (_document is not null)
                _documents.Changed([Paths.FileOf(_document.Path)]);
            OpenClip();
            Bump();
        });

        // A replaced App holds no preview pose and no pending reload.
        options.Main.OnReplaced(() =>
        {
            _reloading = false;
            if (!_posed) return;
            _posed = false;
            RequestPose();
        });
    }

    /// <inheritdoc />
    public int Version
    {
        get
        {
            var s = _options.Surface();
            var focused = string.Equals(s?.FocusedPanel(), PanelIds.Timeline, StringComparison.Ordinal);
            var lane = LaneOrigin();
            var body = s?.Tree.FindKey(BodyKey);
            var lx = lane?.X ?? 0.0;
            var lw = lane?.Width ?? 0.0;
            var bx = body?.X ?? 0.0;
            var by = body?.Y ?? 0.0;
            if (focused != _lastFocused || lx != _lastLaneX || lw != _lastLaneWidth || bx != _lastBodyX || by != _lastBodyY)
            {
                _lastFocused = focused;
                _lastLaneX = lx;
                _lastLaneWidth = lw;
                _lastBodyX = bx;
                _lastBodyY = by;
                _version++;
            }
            return _version;
        }
    }

    private void Bump()
    {
        _version++;
        _options.Rebuild();
    }

    private bool IsEditable => _document is { Editable: true, HasFile: true };
    private double Duration => _document?.Doc?.Duration ?? 0.0;
    private JsonNode? ActiveInstance => _target is PlayerTarget pt ? pt.Instance : null;

    private string PathOf(string reference) => _options.Assets.PathOf(reference) ?? string.Empty;
    private string NameOf(string reference) => _options.Assets.Shown(reference).Name;

    private IReadOnlyList<QuickPickItem<JsonObject>> ClipItems(IReadOnlyList<string> refs)
    {
        if (_options.RefItems is not null)
        {
            return _options.RefItems(refs)
                .Select(static item => new QuickPickItem<JsonObject>(
                    Id: item.Id,
                    Value: new JsonObject { ["clip"] = item.Value },
                    Label: item.Label,
                    Icon: item.Icon,
                    Keys: item.Keys,
                    DisabledReason: item.DisabledReason,
                    Tooltip: item.Tooltip,
                    Group: item.Group,
                    Separator: item.Separator))
                .ToArray();
        }

        var look = _options.Assets.LookOf(ClipKind);
        var list = new QuickPickItem<JsonObject>[refs.Count];
        for (var i = 0; i < refs.Count; i++)
        {
            var r = refs[i];
            var shown = _options.Assets.Shown(r);
            list[i] = new QuickPickItem<JsonObject>(
                Id: r,
                Value: new JsonObject { ["clip"] = r },
                Label: _ => shown.Name,
                Icon: look.Icon);
        }
        return list;
    }

    private async Task<IReadOnlyList<string>> AllClipRefsAsync()
    {
        if (_options.RefsOf is not null)
            return await _options.RefsOf(ClipKind);
        await _options.Assets.PullAsync();
        var items = _options.Assets.Items(ClipKind);
        var refs = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (JsonNodeHelpers.TryGetString(item.Value["path"], out var path))
            {
                var r = _options.Assets.RefOf(ClipKind, path) ?? $"{ClipKind}:{path}";
                refs.Add(r);
            }
        }
        return refs;
    }

    private async Task<ClipData> DecodeClipAsync(JsonObject info, JsonObject? json)
    {
        var clipRef = JsonNodeHelpers.TryGetString(info["ref"], out var r) && r.Length > 0 ? r : (_clip ?? string.Empty);
        var read = await _options.Main.CallAsync("animation.clip_channels", new JsonObject { ["clip"] = clipRef }) as JsonObject;
        return ParseClipData(read, json);
    }

    private static ClipData ParseClipData(JsonObject? read, JsonObject? fileJson)
    {
        var duration = read is not null && JsonNodeHelpers.TryGetDouble(read["duration"], out var d)
            ? d
            : fileJson is not null && JsonNodeHelpers.TryGetDouble(fileJson["duration"], out var fd)
                ? fd
                : 0.0;

        Dictionary<string, string>? targetPaths = null;
        void MergeTargetPaths(JsonObject? obj)
        {
            if (obj is null) return;
            targetPaths ??= new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in obj)
            {
                if (JsonNodeHelpers.TryGetString(v, out var s))
                    targetPaths[k] = s;
            }
        }
        MergeTargetPaths(fileJson?["targetPaths"] as JsonObject);
        MergeTargetPaths(read?["targetPaths"] as JsonObject);

        var readChannels = read?["channels"] as JsonArray;
        var fileChannels = fileJson?["channels"] as JsonArray;
        var source = readChannels is { Count: > 0 } ? readChannels : fileChannels;
        var channels = ImmutableArray.CreateBuilder<ClipChannel>(source?.Count ?? 0);

        if (source is not null)
        {
            for (var i = 0; i < source.Count; i++)
            {
                if (source[i] is not JsonObject co) continue;
                var fc = fileChannels is not null && i < fileChannels.Count ? fileChannels[i] as JsonObject : null;
                var target = JsonNodeHelpers.TryGetInt64(co["target"], out var t) ? (int)t : 0;
                var path = JsonNodeHelpers.TryGetString(co["path"], out var p) ? p : string.Empty;
                var interp = JsonNodeHelpers.TryGetString(co["interpolation"], out var interpStr) ? interpStr : "linear";
                if (JsonNodeHelpers.TryGetString(co["targetPath"], out var tp))
                {
                    targetPaths ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    targetPaths.TryAdd(target.ToString(CultureInfo.InvariantCulture), tp);
                }

                var timesArr = co["times"] as JsonArray ?? fc?["times"] as JsonArray;
                var valuesArr = co["values"] as JsonArray ?? fc?["values"] as JsonArray;
                channels.Add(new ClipChannel(
                    Target: target,
                    Path: path,
                    Interpolation: interp,
                    Times: ReadDoubleArray(timesArr),
                    Values: ReadDoubleArray(valuesArr)));
            }
        }

        var rawEvents = fileJson?["events"] as JsonArray ?? read?["events"] as JsonArray;
        var events = rawEvents is { Count: > 0 } ? (JsonArray)rawEvents.DeepClone() : null;

        return new ClipData(duration, targetPaths, channels.ToImmutable(), events);
    }

    private static ImmutableArray<double> ReadDoubleArray(JsonArray? arr)
    {
        if (arr is null || arr.Count == 0) return [];
        var builder = ImmutableArray.CreateBuilder<double>(arr.Count);
        foreach (var item in arr)
            builder.Add(JsonNodeHelpers.TryGetDouble(item, out var v) ? v : 0.0);
        return builder.MoveToImmutable();
    }

    /// <summary>Encodes a <see cref="ClipData"/> into the JSON payload expected by <c>asset.write</c> for <c>.anim</c> files.</summary>
    public static JsonObject EncodeClip(ClipData clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        var obj = new JsonObject { ["duration"] = clip.Duration };
        if (clip.TargetPaths is not null)
        {
            var tp = new JsonObject();
            foreach (var (k, v) in clip.TargetPaths) tp[k] = v;
            obj["targetPaths"] = tp;
        }
        var chArr = new JsonArray();
        foreach (var c in clip.Channels)
        {
            var times = new JsonArray();
            foreach (var tm in c.Times) times.Add((JsonNode?)JsonValue.Create(tm));
            var values = new JsonArray();
            foreach (var val in c.Values) values.Add((JsonNode?)JsonValue.Create(val));
            chArr.Add((JsonNode)new JsonObject
            {
                ["target"] = c.Target,
                ["path"] = c.Path,
                ["interpolation"] = c.Interpolation,
                ["times"] = times,
                ["values"] = values,
            });
        }
        obj["channels"] = chArr;
        if (clip.Events is { Count: > 0 })
            obj["events"] = (JsonArray)clip.Events.DeepClone();
        return obj;
    }

    private static bool IsErrorCode(Exception ex, string code) =>
        ex is IcicleError ie && string.Equals(ie.Code, code, StringComparison.Ordinal);

    private static bool SameEntityRef(JsonNode? a, JsonNode? b) =>
        a is null && b is null || (a is not null && b is not null && JsonNode.DeepEquals(a, b));

    private void RunCommand(string id, JsonNode? args = null)
    {
        var task = _registry?.RunAsync(id, args, CommandSource.Button, interactive: true);
        if (task is not null)
            _ = task.ContinueWith(_ => Bump(), TaskScheduler.Default);
    }

    // ---- Target & clip resolution ----

    private async Task<TargetState> ReadTargetAsync(string active)
    {
        var app = _options.Playing() && SelectionIds.TryParseEntityNumber(active, out _)
            ? _options.Game
            : _options.Main;
        JsonNode entity = JsonValue.Create(active)!;
        JsonNode? player = null;
        JsonNode? foundInstance = null;
        var slots = new List<string>();
        string? scene = null;

        for (var depth = 0; depth < 64; depth++)
        {
            JsonObject? read;
            try
            {
                read = await app.CallAsync("world.get_components", new JsonObject
                {
                    ["entity"] = entity.DeepClone(),
                    ["components"] = JsonUtil.StringArray([PlayerComponent, InstanceComponent, ChildOfComponent]),
                }) as JsonObject;
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("timeline.read", ex);
                read = null;
            }
            if (read is null) break;

            var entityRef = read["sceneId"] is JsonValue sv && JsonNodeHelpers.TryGetString(sv, out _)
                ? sv.DeepClone()
                : read["entity"]?.DeepClone() ?? entity.DeepClone();
            var comps = read["components"] as JsonObject;
            if (player is null && comps?[PlayerComponent] is JsonObject pObj)
            {
                player = entityRef;
                if (pObj["clip"] is JsonArray clipArr)
                {
                    foreach (var item in clipArr)
                    {
                        if (JsonNodeHelpers.TryGetString(item, out var c) && c.Length > 0)
                            slots.Add(c);
                    }
                }
            }
            if (foundInstance is null && comps?[InstanceComponent] is JsonObject iObj)
            {
                foundInstance = entityRef;
                if (JsonNodeHelpers.TryGetString(iObj["scene"], out var sc))
                    scene = sc;
            }
            var up = comps?[ChildOfComponent] as JsonObject;
            var parentId = 0L;
            var hasParent = up is not null && JsonNodeHelpers.TryGetInt64(up["parent"], out parentId);
            if (!hasParent || (player is not null && foundInstance is not null))
                break;
            entity = JsonValue.Create(parentId)!;
        }

        if (player is null) return new NoPlayerTarget(active);
        string? file = null;
        if (!string.IsNullOrEmpty(scene))
        {
            var f = Paths.FileOf(PathOf(scene));
            if (f.Length > 0) file = f;
        }
        var slotArray = slots.ToImmutableArray();
        return new PlayerTarget(player, foundInstance, slotArray, slotArray, file);
    }

    private async Task<List<string>> ClipsOfFileAsync(string file)
    {
        var result = new List<string>();
        try
        {
            var listed = await _options.Main.CallAsync("asset.file", new JsonObject { ["path"] = file }) as JsonObject;
            if (listed?["assets"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is JsonObject ao &&
                        JsonNodeHelpers.TryGetString(ao["kind"], out var k) &&
                        string.Equals(k, ClipKind, StringComparison.Ordinal) &&
                        JsonNodeHelpers.TryGetString(ao["ref"], out var r))
                    {
                        result.Add(r);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Ignore failed model asset listing.
            EditorAsync.ReportIfUnexpected("timeline.list_models", ex);
        }
        return result;
    }

    private async Task FollowAsync(string? active)
    {
        var token = ++_resolving;
        var next = active is null ? new NoTarget() : await ReadTargetAsync(active);
        if (token != _resolving) return;

        var beforeInstance = ActiveInstance;
        _target = next;
        var file = next is PlayerTarget pt ? pt.File : null;
        var clips = next is PlayerTarget pt2 ? pt2.Clips : [];

        bool OfFile(string reference) =>
            file is not null && PathOf(reference).StartsWith($"{file}#", StringComparison.Ordinal);

        var keep = _clip is not null &&
            (clips.Contains(_clip, StringComparer.Ordinal) || OfFile(_clip)) &&
            SameEntityRef(ActiveInstance, beforeInstance);

        if (!keep)
        {
            if (_posed) EditorAsync.Track(EndPreviewAsync(), "timeline.end_preview");
            ShowClip(clips.Length > 0 ? clips[0] : null);
        }
        Bump();

        if (file is null) return;
        var more = await ClipsOfFileAsync(file);
        if (token != _resolving || _target is not PlayerTarget current) return;

        var merged = new List<string>(current.Clips);
        var seen = new HashSet<string>(current.Clips, StringComparer.Ordinal);
        foreach (var r in more)
        {
            if (seen.Add(r)) merged.Add(r);
        }
        _target = current with { Clips = [.. merged] };
        if (_clip is null && merged.Count > 0)
            ShowClip(merged[0]);
        Bump();
    }

    private void OpenClip()
    {
        var path = _clip is null ? null : _options.Assets.PathOf(_clip);
        if (!string.Equals(path, _document?.Path, StringComparison.Ordinal))
            _document = path is null ? null : _documents.At(path);
    }

    private void ShowClip(string? reference)
    {
        if (string.Equals(reference, _clip, StringComparison.Ordinal)) return;
        CancelTracks();
        _clip = reference;
        OpenClip();
        _document?.Frame();
        _view = null;
        _selected = [];
        _rows.Clear();
        _playing = false;
        _time = 0.0;
        _poseDue = false;
    }

    // ---- Pose preview ----

    private async Task EndPreviewAsync()
    {
        _posed = false;
        _playing = false;
        try
        {
            await _options.Main.CallAsync("animation.clear_preview");
        }
        catch (Exception ex)
        {
            // Ignore when preview is already inactive.
            EditorAsync.ReportIfUnexpected("timeline.end_preview", ex);
        }
    }

    private void RequestPose()
    {
        _poseDue = true;
        _retries = MaxPoseRetries;
        _options.RequestFrame();
    }

    private async Task SendPoseAsync()
    {
        var entity = ActiveInstance;
        if (!_poseDue || _posing || _reloading || _clip is null || entity is null || _options.Playing())
            return;
        _poseDue = false;
        _posing = true;
        try
        {
            await _options.Main.CallAsync("animation.preview", new JsonObject
            {
                ["entity"] = entity.DeepClone(),
                ["clip"] = _clip,
                ["time"] = _time,
            });
            _posed = true;
        }
        catch (Exception ex)
        {
            // A Scene Instance still spawning retries until ready (~2 seconds).
            if (IsErrorCode(ex, IcicleErrorCodes.BadState) && _retries-- > 0)
                _poseDue = true;
        }
        finally
        {
            _posing = false;
            _options.RequestFrame();
        }
    }

    private async Task CheckReloadAsync()
    {
        if (!_reloading || _checking || _clip is null) return;
        _checking = true;
        try
        {
            var info = await _options.Main.CallAsync("asset.info", new JsonObject { ["ref"] = _clip }) as JsonObject;
            if (info is null || !JsonNodeHelpers.TryGetBool(info["pending"], out var pend) || !pend)
                _reloading = false;
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("timeline.reload", ex);
            _reloading = false;
        }
        finally
        {
            _checking = false;
            _options.RequestFrame();
        }
    }

    private async Task FollowPlayAsync()
    {
        if (_following || _target is not PlayerTarget pt || _clip is null) return;
        var targetRef = _clip;
        _following = true;
        try
        {
            var read = await _options.Game.CallAsync("world.get_components", new JsonObject
            {
                ["entity"] = pt.Player.DeepClone(),
                ["components"] = JsonUtil.StringArray([PlayerComponent]),
            }) as JsonObject;
            var pObj = (read?["components"] as JsonObject)?[PlayerComponent] as JsonObject;
            var clips = pObj?["clip"] as JsonArray;
            var times = pObj?["time"] as JsonArray;
            if (clips is null || times is null) return;
            var slot = -1;
            for (var i = 0; i < clips.Count; i++)
            {
                if (JsonNodeHelpers.TryGetString(clips[i], out var c) && string.Equals(c, targetRef, StringComparison.Ordinal))
                {
                    slot = i;
                    break;
                }
            }
            if (slot >= 0 && slot < times.Count &&
                JsonNodeHelpers.TryGetDouble(times[slot], out var at) &&
                string.Equals(targetRef, _clip, StringComparison.Ordinal) &&
                at != _time)
            {
                _time = at;
                Bump();
            }
        }
        catch (Exception ex)
        {
            // Ignore transient reads during Play teardown.
            EditorAsync.ReportIfUnexpected("timeline.follow_play", ex);
        }
        finally
        {
            _following = false;
        }
    }

    private void Seek(double to)
    {
        if (_options.Playing()) return;
        _time = Math.Clamp(to, 0.0, Duration);
        RequestPose();
        Bump();
    }

    // ---- Pointer gestures ----

    private LaneBounds? LaneOrigin()
    {
        var ruler = _options.Surface()?.Tree.FindKey(RulerKey);
        return ruler is null ? null : new LaneBounds(ruler.X, ruler.Width);
    }

    private (int Row, double LaneX)? TrackAt(double x, double y)
    {
        var s = _options.Surface();
        var list = s?.Tree.FindKey(TracksKey);
        var lane = LaneOrigin();
        var data = _document?.Doc;
        if (s is null || list is null || lane is null || data is null) return null;
        var rowHeight = list.Node.Virtual?.RowHeight ?? 24.0;
        var (_, scroll) = s.Tree.ScrollPosition(list.Id);
        var row = (int)Math.Floor((y - list.Y + scroll) / rowHeight);
        if (row < 0 || row >= data.Channels.Length) return null;
        return (row, x - lane.X);
    }

    private KeyRef? KeyAt(int row, double laneX)
    {
        if (_view is not { } v || _document?.Doc is not { } data || row < 0 || row >= data.Channels.Length)
            return null;
        var times = data.Channels[row].Times;
        KeyRef? best = null;
        var gap = KeyHitPx;
        for (var i = 0; i < times.Length; i++)
        {
            var d = Math.Abs(TimelineTime.TimeToX(v, times[i]) - laneX);
            if (d <= gap)
            {
                gap = d;
                best = new KeyRef(row, i);
            }
        }
        return best;
    }

    private bool IsSelected(KeyRef key)
    {
        foreach (var k in _selected)
        {
            if (k == key) return true;
        }
        return false;
    }

    private List<KeyRef> KeysInRect(double ax, double ay, double bx, double by)
    {
        var result = new List<KeyRef>();
        var s = _options.Surface();
        var list = s?.Tree.FindKey(TracksKey);
        var lane = LaneOrigin();
        var data = _document?.Doc;
        if (s is null || list is null || lane is null || data is null || _view is not { } v)
            return result;
        var rowHeight = list.Node.Virtual?.RowHeight ?? 24.0;
        var (_, scroll) = s.Tree.ScrollPosition(list.Id);
        var x0 = Math.Min(ax, bx);
        var x1 = Math.Max(ax, bx);
        var y0 = Math.Min(ay, by);
        var y1 = Math.Max(ay, by);
        for (var ch = 0; ch < data.Channels.Length; ch++)
        {
            var y = list.Y + ch * rowHeight + rowHeight / 2.0 - scroll;
            if (y < y0 - KeyHitPx || y > y1 + KeyHitPx) continue;
            var times = data.Channels[ch].Times;
            for (var i = 0; i < times.Length; i++)
            {
                var x = lane.X + TimelineTime.TimeToX(v, times[i]);
                if (x >= x0 - KeyHitPx && x <= x1 + KeyHitPx)
                    result.Add(new KeyRef(ch, i));
            }
        }
        return result;
    }

    private void PressTracks(UiPointerEvent e)
    {
        if (e.Button != 0) return;
        var hit = TrackAt(e.X, e.Y);
        if (hit is null)
        {
            _gesture = null;
            return;
        }
        var (row, lx) = hit.Value;
        var ctrl = (e.Modifiers & InputModifier.Control) != 0;
        var shift = (e.Modifiers & InputModifier.Shift) != 0;
        if (lx < 0.0)
        {
            if (ctrl)
            {
                if (!_rows.Remove(row)) _rows.Add(row);
            }
            else
            {
                _rows.Clear();
                _rows.Add(row);
            }
            Bump();
            return;
        }

        var key = KeyAt(row, lx);
        var additive = ctrl || shift;
        if (key is not { } k)
        {
            if (!additive) _selected = [];
            _gesture = new BoxGesture(e.X, e.Y, _selected);
            Bump();
            return;
        }
        if (ctrl && IsSelected(k))
        {
            _selected = [.. _selected.Where(x => x != k)];
            Bump();
            return;
        }
        if (!IsSelected(k))
            _selected = additive ? _selected.Add(k) : [k];
        if (_document is { Editable: true, HasFile: true, File: { } from })
            _gesture = new KeysGesture(_document, from, _selected, e.X);
        Bump();
    }

    private void DragTracks(UiDragEvent e)
    {
        if (_view is not { } v) return;
        if (_gesture is BoxGesture box)
        {
            box.ToX = e.X;
            box.ToY = e.Y;
            var inside = KeysInRect(box.X, box.Y, box.ToX, box.ToY);
            var builder = ImmutableArray.CreateBuilder<KeyRef>(box.Base.Length + inside.Count);
            builder.AddRange(box.Base);
            foreach (var k in inside)
            {
                if (!box.Base.Contains(k)) builder.Add(k);
            }
            _selected = builder.ToImmutable();
            Bump();
            return;
        }
        if (_gesture is not KeysGesture kg) return;
        if (kg.Group is null && Math.Abs(e.X - kg.X) <= DragThresholdPx) return;
        kg.Group ??= _options.Main.Undo.Begin(
            static m => m.Get(I18nKeys.TimelineMoveKeys),
            new UndoBeginOptions(Stop: () => StopTracksAsync(kg)));
        var moved = TimelineKeys.MoveKeys(kg.From, kg.Keys, (e.X - kg.X) / v.Scale);
        if (TimelineKeys.ContentEquals(moved.Clip, kg.Document.Doc)) return;
        _seen = moved.Clip;
        _selected = moved.Keys;
        kg.Document.Preview(moved.Clip);
    }

    private async Task ReleaseTracksAsync()
    {
        var g = _gesture;
        _gesture = null;
        if (g is BoxGesture) Bump();
        if (g is not KeysGesture { Group: { } group } kg) return;
        var written = kg.Document.Doc is { } doc ? kg.Document.CommitAsync(doc, group) : null;
        group.End(written);
        if (written is not null) await written;
    }

    private Task StopTracksAsync(KeysGesture kg)
    {
        _gesture = null;
        _seen = kg.From;
        _selected = kg.Keys;
        return kg.Document.RevertAsync();
    }

    private void CancelTracks()
    {
        var g = _gesture;
        _gesture = null;
        if (g is KeysGesture { Group: { } group })
            EditorAsync.Track(group.CancelAsync(), "timeline.cancel_keys");
        Bump();
    }

    private void Scrub(double x)
    {
        var lane = LaneOrigin();
        if (lane is null || _view is not { } v) return;
        _playing = false;
        Seek(TimelineTime.Snap(TimelineTime.XToTime(v, x - lane.X)));
    }

    private void HandleWheel(UiWheelEvent e)
    {
        var lane = LaneOrigin();
        if (lane is null || _view is not { } v) return;
        var ticks = e.Dy != 0.0 ? e.Dy : e.Dx;
        if ((e.Modifiers & InputModifier.Control) != 0)
        {
            e.Stop();
            _view = TimelineTime.ZoomAt(v, e.X - lane.X, Math.Pow(1.25, Math.Sign(ticks)));
            Bump();
        }
        else if ((e.Modifiers & InputModifier.Shift) != 0)
        {
            e.Stop();
            _view = v with { Start = v.Start - (Math.Sign(ticks) * 60.0) / v.Scale };
            Bump();
        }
    }

    // ---- UI construction ----

    private UiNode CommandButton(BuildContext ctx, string command, IconName glyph, bool? on = null) =>
        EditorControls.IconButton(ctx.Tokens, new IconButtonSpec(
            Key: command,
            Icon: glyph,
            Tooltip: ctx.CommandTooltip(command),
            On: on,
            OnClick: _ => RunCommand(command)));

    private UiNode TextButton(BuildContext ctx, string command)
    {
        var t = ctx.Tokens;
        var tip = ctx.CommandTooltip(command);
        var disabled = tip.Reason is not null;
        return new UiNode
        {
            Key = command,
            Role = UiRole.Button,
            Name = tip.Title,
            States = new UiStates { Disabled = disabled },
            Tooltip = tip,
            Style = new UiStyle
            {
                Height = t.Size.Control,
                FlexShrink = 0.0,
                Padding = Edges.Symmetric(0.0, 8.0),
                Radius = t.Radius.Sm,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Background = t.Color.Surface.Raised,
                Color = disabled ? t.Color.Text.Disabled : t.Color.Text.Primary,
            },
            Variants = disabled
                ? new UiVariants()
                : new UiVariants { Hover = new UiPaintStyle { Background = ColorMath.Composite(t.Color.State.Hover, t.Color.Surface.Raised) } },
            Text = new UiText(tip.Title, EditorControls.TextStyleOf(t.Type.Body)),
            OnClick = _ => RunCommand(command),
        };
    }

    private UiNode BuildToolbar(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var fmt = ctx.Formatters;
        var frame = Math.Floor(_time * TimelineTime.Fps + 0.5);
        var readout = EditorControls.TextStyleOf(t.Type.Body, TnumFeatures);

        var children = new List<UiNode>
        {
            CommandButton(ctx, "timeline.first-frame", IconName.SkipBack),
            CommandButton(ctx, "timeline.toggle-playback", _playing ? IconName.Pause : IconName.Play, _playing),
            CommandButton(ctx, "timeline.last-frame", IconName.SkipForward),
            CommandButton(ctx, "timeline.toggle-loop", IconName.Loop, _loop),
            new()
            {
                Key = "readout",
                Style = new UiStyle
                {
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 8.0,
                    Padding = Edges.Symmetric(0.0, 8.0),
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "frame",
                        Style = new UiStyle { MinWidth = 32.0, Color = t.Color.Text.Primary },
                        Text = new UiText(fmt.Integer(frame), readout, Verbatim: true),
                    },
                    new UiNode
                    {
                        Key = "seconds",
                        Style = new UiStyle { Color = t.Color.Text.Tertiary },
                        Text = new UiText(fmt.Quantity(_time, LocaleUnits.Seconds, 2), readout, Verbatim: true),
                    },
                ],
            },
            new() { Key = "spacer", Style = new UiStyle { FlexGrow = 1.0 } },
        };

        if (_document is { Editable: false })
            children.Add(TextButton(ctx, "timeline.make-editable"));

        children.Add(CommandButton(ctx, "timeline.add-key", IconName.AddKeyframe));

        var baseTip = ctx.CommandTooltip("timeline.pick-clip");
        IReadOnlyList<string>? clipData = null;
        if (_clip is not null)
        {
            var cp = PathOf(_clip);
            var cid = cp.Length > 0 ? _options.Assets.IdOf(cp) : null;
            var lines = new List<string>(2);
            if (cp.Length > 0) lines.Add(cp);
            if (!string.IsNullOrEmpty(cid)) lines.Add(cid);
            if (lines.Count > 0) clipData = lines;
        }
        var clipLabel = _clip is null ? msg.Get(I18nKeys.TimelineClip) : NameOf(_clip);
        var pickerName = _clip is null
            ? msg.Get(I18nKeys.TimelineClip)
            : msg.Format(I18nKeys.AssetsTyped, ("name", clipLabel), ("type", msg.Get(I18nKeys.TimelineClip)));

        children.Add(new UiNode
        {
            Key = "clip-picker",
            Role = UiRole.Button,
            Name = pickerName,
            Tooltip = clipData is not null ? baseTip with { Data = clipData } : baseTip,
            Style = new UiStyle
            {
                Height = t.Size.Control,
                MaxWidth = 220.0,
                FlexShrink = 1.0,
                MinWidth = 0.0,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 4.0,
                Padding = new Edges(0.0, 6.0, 0.0, 8.0),
                Radius = t.Radius.Sm,
                Background = t.Color.Surface.Control,
                Color = t.Color.Text.Primary,
            },
            Variants = new UiVariants
            {
                Hover = new UiPaintStyle { Background = ColorMath.Composite(t.Color.State.Hover, t.Color.Surface.Control) },
            },
            Children =
            [
                EditorControls.IconNode("icon", _options.Assets.LookOf(ClipKind, t).Icon, t.Size.IconSm, new UiStyle
                {
                    FlexShrink = 0.0,
                    Color = t.Color.Text.Secondary,
                }),
                new UiNode
                {
                    Key = "name",
                    Style = new UiStyle { FlexShrink = 1.0, MinWidth = 0.0 },
                    Text = new UiText(
                        clipLabel,
                        EditorControls.TextStyleOf(t.Type.Body),
                        Verbatim: true,
                        MaxLines: 1,
                        Overflow: TextOverflow.EllipsisMiddle),
                },
                EditorControls.IconNode("chevron", IconName.ChevronDown, t.Size.IconSm, new UiStyle
                {
                    FlexShrink = 0.0,
                    Color = t.Color.Text.Tertiary,
                }),
            ],
            OnClick = _ => RunCommand("timeline.pick-clip"),
        });

        return new UiNode
        {
            Key = "timeline-toolbar",
            Role = UiRole.Toolbar,
            Name = msg.Get(I18nKeys.PanelsTimeline),
            Style = new UiStyle
            {
                Height = t.Size.Toolbar,
                FlexShrink = 0.0,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 4.0,
                Padding = Edges.Symmetric(0.0, 8.0),
            },
            Children = children,
        };
    }

    private UiNode BuildEmpty(BuildContext ctx, string message, string? hint = null, string? command = null) =>
        EditorControls.EmptyState(
            ctx,
            "timeline-empty",
            message,
            detail: hint,
            actions: command is not null ? [EditorControls.CommandLink(ctx, command, id => RunCommand(id))] : null);

    private UiNode BuildRuler(BuildContext ctx, double width)
    {
        var t = ctx.Tokens;
        var fmt = ctx.Formatters;
        var msg = ctx.Messages;
        var labelStyle = EditorControls.TextStyleOf(t.Type.Caption, TnumFeatures);
        var children = new List<UiNode>();
        var x = 0.0;
        if (_view is { } v)
        {
            x = TimelineTime.TimeToX(v, _time);
            foreach (var tick in TimelineTime.RulerTicks(v, width))
            {
                var tx = Math.Round(TimelineTime.TimeToX(v, (double)tick.Frame / TimelineTime.Fps));
                children.Add(new UiNode
                {
                    Key = string.Create(CultureInfo.InvariantCulture, $"tick-{tick.Frame}"),
                    PointerEvents = UiPointerEvents.None,
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = tx,
                        Bottom = 0.0,
                        Width = t.Stroke.Hairline,
                        Height = tick.Major ? 8.0 : 4.0,
                        Background = tick.Major ? t.Color.Border.Strong : t.Color.Border.Default,
                    },
                });
                if (tick.Major)
                {
                    children.Add(new UiNode
                    {
                        Key = string.Create(CultureInfo.InvariantCulture, $"label-{tick.Frame}"),
                        PointerEvents = UiPointerEvents.None,
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = tx + 4.0,
                            Top = 2.0,
                            Color = t.Color.Text.Tertiary,
                        },
                        Text = new UiText(fmt.Integer(tick.Frame), labelStyle, Verbatim: true),
                    });
                }
            }
        }
        children.Add(new UiNode
        {
            Key = "playhead",
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = Math.Round(x) - 4.0,
                Top = 2.0,
                Width = 9.0,
                Height = 12.0,
                Radius = t.Radius.Sm,
                Background = t.Color.Accent.Base,
            },
        });

        return new UiNode
        {
            Key = RulerKey,
            Role = UiRole.Slider,
            Name = msg.Get(I18nKeys.TimelineRuler),
            Interactive = true,
            Style = new UiStyle
            {
                Position = PositionMode.Relative,
                FlexGrow = 1.0,
                Height = RulerHeight,
                Overflow = OverflowMode.Clip,
                Cursor = "ew-resize",
            },
            OnPointerDown = e =>
            {
                if (e.Button != 0) return;
                _gesture = new ScrubGesture();
                Scrub(e.X);
            },
            OnDrag = e =>
            {
                if (_gesture is ScrubGesture) Scrub(e.X);
            },
            OnPointerUp = _ => _gesture = null,
            Children = children,
        };
    }

    private UiNode BuildTrack(BuildContext ctx, int channel, double width, bool focused)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var data = _document?.Doc;
        if (data is null || channel < 0 || channel >= data.Channels.Length)
            return new UiNode { Key = string.Create(CultureInfo.InvariantCulture, $"track-{channel}") };
        var c = data.Channels[channel];
        var targetKey = c.Target.ToString(CultureInfo.InvariantCulture);
        var name = data.TargetPaths is not null && data.TargetPaths.TryGetValue(targetKey, out var fullPath)
            ? Paths.BaseName(fullPath)
            : $"#{targetKey}";
        var picked = _rows.Contains(channel);
        var selectionBg = focused ? t.Color.Selection.Focused : t.Color.Selection.Unfocused;
        var keys = new List<UiNode>();
        if (_view is { } v)
        {
            var canEdit = IsEditable;
            for (var index = 0; index < c.Times.Length; index++)
            {
                var kx = TimelineTime.TimeToX(v, c.Times[index]);
                if (kx < -KeyHitPx || kx > width + KeyHitPx) continue;
                var on = IsSelected(new KeyRef(channel, index));
                keys.Add(EditorControls.IconNode(
                    string.Create(CultureInfo.InvariantCulture, $"key-{index}"),
                    IconName.Keyframe,
                    t.Size.IconXs,
                    new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = Math.Round(kx) - t.Size.IconXs / 2.0,
                        Top = (t.Size.Row - t.Size.IconXs) / 2.0,
                        Color = on
                            ? t.Color.Accent.Base
                            : canEdit ? t.Color.Text.Secondary : t.Color.Text.Tertiary,
                    }) with
                {
                    PointerEvents = UiPointerEvents.None,
                });
            }
        }

        return new UiNode
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"track-{channel}"),
            Role = UiRole.ListItem,
            Name = msg.Format(I18nKeys.TimelineTrack, ("target", name), ("path", c.Path)),
            States = new UiStates { Selected = picked },
            Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center },
            Children =
            [
                new UiNode
                {
                    Key = "name",
                    Style = new UiStyle
                    {
                        Width = NamesWidth,
                        Height = DimensionValue.Percent(100),
                        FlexShrink = 0.0,
                        FlexDirection = FlexDirection.Row,
                        AlignItems = AlignItems.Center,
                        Gap = 6.0,
                        Padding = new Edges(0.0, 8.0, 0.0, 12.0),
                        Margin = Edges.Symmetric(0.0, 4.0),
                        Radius = t.Radius.Sm,
                        Background = picked ? selectionBg : null,
                        Color = picked ? t.Color.Text.Primary : t.Color.Text.Secondary,
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "target",
                            Style = new UiStyle { FlexShrink = 1.0, MinWidth = 0.0 },
                            Text = new UiText(name, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true, MaxLines: 1),
                        },
                        new UiNode
                        {
                            Key = "path",
                            Style = new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Tertiary },
                            Text = new UiText(c.Path, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: true),
                        },
                    ],
                },
                new UiNode
                {
                    Key = "lane",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Relative,
                        FlexGrow = 1.0,
                        Height = DimensionValue.Percent(100),
                        Overflow = OverflowMode.Clip,
                    },
                    Children = keys,
                },
            ],
        };
    }

    private UiNode BuildTracks(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var s = _options.Surface();
        var focused = string.Equals(s?.FocusedPanel(), PanelIds.Timeline, StringComparison.Ordinal);
        var lane = LaneOrigin();
        var width = lane?.Width ?? 0.0;
        var count = _document?.Doc?.Channels.Length ?? 0;
        var bodyBox = s?.Tree.FindKey(BodyKey);
        _lastFocused = focused;
        _lastLaneX = lane?.X ?? 0.0;
        _lastLaneWidth = width;
        _lastBodyX = bodyBox?.X ?? 0.0;
        _lastBodyY = bodyBox?.Y ?? 0.0;

        var list = UiTree.VirtualList(
            key: TracksKey,
            count: count,
            rowHeight: t.Size.Row,
            row: i => BuildTrack(ctx, i, width, focused),
            style: new UiStyle { FlexGrow = 1.0, FlexBasis = 0.0, MinHeight = 0.0 }) with
        {
            Name = msg.Get(I18nKeys.TimelineTracks),
            Focusable = true,
            DefaultFocus = true,
            Interactive = true,
            OnPointerDown = PressTracks,
            OnDrag = DragTracks,
            OnPointerUp = e => EditorAsync.Track(ReleaseTracksAsync(), "timeline.release_tracks"),
            OnPointerCancel = CancelTracks,
        };

        var children = new List<UiNode>(4)
        {
            new()
            {
                Key = "header",
                Style = new UiStyle
                {
                    Height = RulerHeight,
                    FlexShrink = 0.0,
                    FlexDirection = FlexDirection.Row,
                    Border = new UiBorder(new Sides(0.0, 0.0, t.Stroke.Hairline, 0.0), t.Color.Border.Subtle),
                },
                Children =
                [
                    new UiNode { Key = "corner", Style = new UiStyle { Width = NamesWidth, FlexShrink = 0.0 } },
                    BuildRuler(ctx, width),
                ],
            },
            list,
        };

        if (_view is { } v && bodyBox is not null && lane is not null)
        {
            children.Add(new UiNode
            {
                Key = "playhead-line",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = lane.X - bodyBox.X + Math.Round(TimelineTime.TimeToX(v, _time)),
                    Top = 0.0,
                    Width = t.Stroke.Hairline,
                    Height = DimensionValue.Percent(100),
                    Background = t.Color.Accent.Base,
                },
            });
        }

        if (_gesture is BoxGesture box && bodyBox is not null)
        {
            children.Add(new UiNode
            {
                Key = "box",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = Math.Min(box.X, box.ToX) - bodyBox.X,
                    Top = Math.Min(box.Y, box.ToY) - bodyBox.Y,
                    Width = Math.Abs(box.ToX - box.X),
                    Height = Math.Abs(box.ToY - box.Y),
                    Background = t.Color.Accent.Muted,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Accent.Base),
                },
            });
        }

        return new UiNode
        {
            Key = BodyKey,
            Style = new UiStyle
            {
                Position = PositionMode.Relative,
                FlexGrow = 1.0,
                MinHeight = 0.0,
                FlexDirection = FlexDirection.Column,
            },
            OnWheel = HandleWheel,
            Children = children,
        };
    }

    // ---- Public lifecycle & state ----

    /// <inheritdoc />
    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var msg = ctx.Messages;
        var body = _target switch
        {
            NoTarget => BuildEmpty(ctx, msg.Get(I18nKeys.TimelineNoClip), msg.Get(I18nKeys.TimelineSelectHint)),
            NoPlayerTarget => BuildEmpty(ctx, msg.Get(I18nKeys.TimelineNoPlayer), command: "timeline.add-player"),
            PlayerTarget pt when pt.Clips.IsEmpty => BuildEmpty(ctx, msg.Get(I18nKeys.TimelineNoClips), command: "timeline.assign-clip"),
            _ when _document?.Error is not null => BuildEmpty(ctx, msg.Get(I18nKeys.TimelineFailed)),
            _ when _document?.Doc is null => BuildEmpty(ctx, msg.Get(I18nKeys.TimelineLoading)),
            _ => BuildTracks(ctx),
        };
        var children = _target is PlayerTarget && _clip is not null
            ? new[] { BuildToolbar(ctx), body }
            : new[] { body };

        return new UiNode
        {
            Key = "timeline",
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

    /// <summary>Resets target and preview state when a new project opens.</summary>
    public void Opened()
    {
        _resolving++;
        _target = new NoTarget();
        _followed = string.Empty;
        _posed = false;
        ShowClip(null);
        Bump();
    }

    /// <summary>Notifies the Timeline that components changed in <c>main</c> (null triggers full reread).</summary>
    public void Changed(IReadOnlySet<string>? components)
    {
        if (components is null ||
            components.Contains(PlayerComponent) ||
            components.Contains(InstanceComponent) ||
            components.Contains(ChildOfComponent))
        {
            _followed = string.Empty;
        }
    }

    /// <summary>Snapshot exposed via <c>editor.state</c>.</summary>
    public EditorTimelineState State() =>
        new(_clip, _time, _playing, _loop);

    /// <summary>Once per frame: resolves active target, refreshes document, advances preview playback, and dispatches pose RPCs.</summary>
    public void Frame(double dt)
    {
        var active = _options.Selection().Active;
        var isPlayMode = _options.Playing();
        var key = string.Create(CultureInfo.InvariantCulture, $"{active}|{_options.Main.Undo.Position}|{isPlayMode}");
        if (!string.Equals(key, _followed, StringComparison.Ordinal))
        {
            _followed = key;
            EditorAsync.Track(FollowAsync(active), "timeline.follow");
        }

        if (_gesture is not KeysGesture)
            _document?.Frame();

        var data = _document?.Doc;
        if (!ReferenceEquals(data, _seen))
        {
            _seen = data;
            _selected = [];
            if (_posed) RequestPose();
            Bump();
        }

        if (isPlayMode && (_posed || _playing))
            EditorAsync.Run(EndPreviewAndBumpAsync, "timeline.end_preview");
        if (isPlayMode)
            EditorAsync.Track(FollowPlayAsync(), "timeline.follow_play");

        if (data is not null && !_view.HasValue)
        {
            var lane = LaneOrigin();
            if (lane is not null && lane.Width > 0.0)
            {
                _view = TimelineTime.FrameAll(data.Duration, lane.Width);
                Bump();
            }
        }

        if (_playing && data is not null)
        {
            var next = _time + dt;
            if (next >= data.Duration)
            {
                if (_loop && data.Duration > 0.0)
                {
                    next %= data.Duration;
                }
                else
                {
                    next = data.Duration;
                    _playing = false;
                }
            }
            _time = next;
            RequestPose();
            Bump();
        }

        EditorAsync.Track(CheckReloadAsync(), "timeline.check_reload");
        EditorAsync.Track(SendPoseAsync(), "timeline.send_pose");
    }

    private async Task EndPreviewAndBumpAsync()
    {
        await EndPreviewAsync();
        Bump();
    }

    // ---- Command registration (18 commands) ----

    private Func<MessageCatalog, string>? NeedsStop() =>
        _options.Playing() ? static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying) : null;

    private Func<MessageCatalog, string>? NeedsClip() =>
        _document?.Doc is null ? static m => m.Get(I18nKeys.TimelineNoClipShown) : null;

    private Func<MessageCatalog, string>? NeedsEdit() =>
        NeedsClip() ?? (IsEditable ? null : static m => m.Get(I18nKeys.TimelineReadOnly));

    private List<double> KeyTimes()
    {
        var set = new HashSet<double>();
        if (_document?.Doc is { } data)
        {
            foreach (var c in data.Channels)
            {
                foreach (var tm in c.Times) set.Add(tm);
            }
        }
        var sorted = set.ToList();
        sorted.Sort();
        return sorted;
    }

    /// <summary>Registers all 18 <c>timeline.*</c> Editor commands.</summary>
    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;

        void RegisterStep(string id, string titleKey, Func<double> targetTime) =>
            commands.Register(new EditorCommand(
                Id: id,
                Title: m => m.Get("commands", titleKey),
                Run: (_, _) =>
                {
                    _playing = false;
                    Seek(targetTime());
                    return Task.FromResult<JsonNode?>(null);
                })
            {
                Enabled = _ => NeedsClip(),
            });

        commands.Register(new EditorCommand(
            Id: "timeline.toggle-playback",
            Title: static m => m.Get(I18nKeys.CommandsTimelineTogglePlayback),
            Run: (_, _) =>
            {
                _playing = !_playing;
                if (_playing && _time >= Duration && !_loop) _time = 0.0;
                RequestPose();
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Play,
            Enabled = _ => NeedsClip() ?? NeedsStop(),
            Checked = _ => _playing,
        });

        commands.Register(new EditorCommand(
            Id: "timeline.toggle-loop",
            Title: static m => m.Get(I18nKeys.CommandsTimelineToggleLoop),
            Run: (_, _) =>
            {
                _loop = !_loop;
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Loop,
            Checked = _ => _loop,
        });

        RegisterStep("timeline.previous-frame", "timelinePreviousFrame", () => TimelineTime.Snap(_time - 1.0 / TimelineTime.Fps));
        RegisterStep("timeline.next-frame", "timelineNextFrame", () => TimelineTime.Snap(_time + 1.0 / TimelineTime.Fps));
        RegisterStep("timeline.back-ten-frames", "timelineBackTenFrames", () => TimelineTime.Snap(_time - 10.0 / TimelineTime.Fps));
        RegisterStep("timeline.forward-ten-frames", "timelineForwardTenFrames", () => TimelineTime.Snap(_time + 10.0 / TimelineTime.Fps));
        RegisterStep("timeline.first-frame", "timelineFirstFrame", static () => 0.0);
        RegisterStep("timeline.last-frame", "timelineLastFrame", () => Duration);
        RegisterStep("timeline.previous-key", "timelinePreviousKey", () =>
        {
            var keys = KeyTimes();
            for (var i = keys.Count - 1; i >= 0; i--)
            {
                if (keys[i] < _time - TimelineKeys.SameTimeEpsilon) return keys[i];
            }
            return _time;
        });
        RegisterStep("timeline.next-key", "timelineNextKey", () =>
        {
            var keys = KeyTimes();
            for (var i = 0; i < keys.Count; i++)
            {
                if (keys[i] > _time + TimelineKeys.SameTimeEpsilon) return keys[i];
            }
            return _time;
        });

        commands.Register(new EditorCommand(
            Id: "timeline.frame-all",
            Title: static m => m.Get(I18nKeys.CommandsTimelineFrameAll),
            Run: (_, _) =>
            {
                var lane = LaneOrigin();
                if (lane is not null) _view = TimelineTime.FrameAll(Duration, lane.Width);
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Enabled = _ => NeedsClip(),
        });

        commands.Register(new EditorCommand(
            Id: "timeline.add-key",
            Title: static m => m.Get(I18nKeys.CommandsTimelineAddKey),
            Run: async (ctx, _) =>
            {
                var to = _document;
                if (to is null) return null;
                JsonObject? read = null;
                try
                {
                    read = await _options.Main.CallAsync("animation.clip_channels", new JsonObject
                    {
                        ["clip"] = to.Ref,
                        ["at"] = _time,
                    }) as JsonObject;
                }
                catch (IcicleError ex) when (string.Equals(ex.Code, IcicleErrorCodes.InvalidParams, StringComparison.Ordinal))
                {
                    read = null;
                }
                if (to.File is not { } file) return null;
                var channelIndices = _rows.Count > 0
                    ? _rows.OrderBy(static i => i).ToArray()
                    : Enumerable.Range(0, file.Channels.Length).ToArray();
                var sampledChannels = read?["channels"] as JsonArray;
                var values = new IReadOnlyList<double>[channelIndices.Length];
                for (var i = 0; i < channelIndices.Length; i++)
                {
                    var chIdx = channelIndices[i];
                    if (sampledChannels is not null &&
                        chIdx >= 0 && chIdx < sampledChannels.Count &&
                        sampledChannels[chIdx] is JsonObject co &&
                        co["value"] is JsonArray valArr)
                    {
                        values[i] = ReadDoubleArray(valArr);
                    }
                    else if (chIdx >= 0 && chIdx < file.Channels.Length)
                    {
                        values[i] = TimelineKeys.SampleChannel(file.Channels[chIdx], _time);
                    }
                    else
                    {
                        values[i] = [];
                    }
                }
                var updated = TimelineKeys.InsertKeys(file, channelIndices, TimelineTime.Snap(_time), values);
                await to.CommitAsync(updated, ctx.Group, new CommitOptions(Rejects: true));
                return null;
            })
        {
            Icon = IconName.AddKeyframe,
            Enabled = _ => NeedsEdit(),
        });

        commands.Register(new EditorCommand(
            Id: "timeline.delete-keys",
            Title: static m => m.Get(I18nKeys.CommandsTimelineDeleteKeys),
            Run: async (ctx, _) =>
            {
                if (_document is { File: { } before } doc)
                {
                    await doc.CommitAsync(
                        TimelineKeys.DeleteKeys(before, _selected),
                        ctx.Group,
                        new CommitOptions(Rejects: true));
                }
                return null;
            })
        {
            Icon = IconName.Delete,
            Enabled = _ => NeedsEdit() ?? (_selected.IsEmpty ? static m => m.Get(I18nKeys.TimelineNoKeys) : null),
        });

        commands.Register(new EditorCommand(
            Id: "timeline.pick-clip",
            Title: static m => m.Get(I18nKeys.CommandsTimelinePickClip),
            Run: (ctx, args) =>
            {
                var clipRef = ((JsonObject)args!)["clip"]!.GetValue<string>();
                if (_posed) EditorAsync.Track(EndPreviewAsync(), "timeline.end_preview");
                ShowClip(clipRef);
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = ClipArgsSchema,
            Enabled = _ => _target is PlayerTarget { Clips.IsEmpty: false }
                ? null
                : static m => m.Get(I18nKeys.TimelineNoPlayerShown),
            Ask = async ctx =>
            {
                var clips = _target is PlayerTarget pt ? (IReadOnlyList<string>)pt.Clips : [];
                var (picked, val) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsSearchClips),
                    Items: ClipItems(clips),
                    ActiveId: _clip));
                return picked && val is not null ? (true, (JsonNode)val) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "timeline.make-editable",
            Title: static m => m.Get(I18nKeys.CommandsTimelineMakeEditable),
            Run: async (ctx, _) =>
            {
                var currentRef = _clip;
                var data = _document?.Doc;
                if (currentRef is null || data is null || _target is not PlayerTarget pt)
                    return null;
                var path = PathOf(currentRef);
                var hash = path.IndexOf('#', StringComparison.Ordinal);
                var file = hash < 0 ? path : path[..hash];
                var (stem, _) = _options.Assets.Split(file);
                var basePath = hash < 0 ? stem : $"{stem}-{Paths.BaseName(path[(hash + 1)..])}";
                string? written = null;
                for (var n = 1; written is null && n < 100; n++)
                {
                    var to = n == 1
                        ? $"{basePath}{AssetSuffixes.Anim}"
                        : string.Create(CultureInfo.InvariantCulture, $"{basePath}-{n}{AssetSuffixes.Anim}");
                    try
                    {
                        await _options.Main.CallAsync("asset.write", new JsonObject
                        {
                            ["path"] = to,
                            ["json"] = EncodeClip(data),
                            ["create"] = true,
                        });
                        written = to;
                    }
                    catch (Exception ex) when (IsErrorCode(ex, IcicleErrorCodes.Conflict))
                    {
                        // Name taken; try the next numeric suffix.
                    }
                }
                if (written is null)
                    throw new InvalidOperationException($"Every name like \"{basePath}{AssetSuffixes.Anim}\" is taken.");

                if (_options.RelistAssets is not null) await _options.RelistAssets();
                else await _options.Assets.PullAsync();

                var nextRef = _options.Assets.RefOf(ClipKind, written) ?? $"{ClipKind}:{written}";
                var read = await _options.Main.CallAsync("world.get_components", new JsonObject
                {
                    ["entity"] = pt.Player.DeepClone(),
                    ["components"] = JsonUtil.StringArray([PlayerComponent]),
                }) as JsonObject;
                var pObj = (read?["components"] as JsonObject)?[PlayerComponent] as JsonObject;
                if (pObj?["clip"] is JsonArray slotsArr)
                {
                    var replacedAny = false;
                    var nextSlots = new JsonArray();
                    foreach (var item in slotsArr)
                    {
                        if (JsonNodeHelpers.TryGetString(item, out var s) && string.Equals(s, currentRef, StringComparison.Ordinal))
                        {
                            nextSlots.Add((JsonNode?)JsonValue.Create(nextRef));
                            replacedAny = true;
                        }
                        else
                        {
                            nextSlots.Add(item?.DeepClone());
                        }
                    }
                    if (replacedAny)
                    {
                        await ctx.CallAsync(_options.Main.Id, "world.mutate_components", new JsonObject
                        {
                            ["entity"] = pt.Player.DeepClone(),
                            ["components"] = new JsonObject
                            {
                                [PlayerComponent] = new JsonObject { ["clip"] = nextSlots },
                            },
                        });
                    }
                }
                ShowClip(nextRef);
                _followed = string.Empty;
                Bump();
                return new JsonObject { ["path"] = written };
            })
        {
            Enabled = _ => NeedsStop() ?? NeedsClip() ?? (_document?.Editable == true
                ? static m => m.Get(I18nKeys.TimelineReadOnly)
                : null),
        });

        commands.Register(new EditorCommand(
            Id: "timeline.add-player",
            Title: static m => m.Get(I18nKeys.CommandsTimelineAddPlayer),
            Run: async (ctx, _) =>
            {
                if (_target is not NoPlayerTarget npt) return null;
                await ctx.CallAsync(_options.Main.Id, "world.insert_components", new JsonObject
                {
                    ["entity"] = npt.Entity,
                    ["components"] = new JsonObject { [PlayerComponent] = new JsonObject() },
                });
                _followed = string.Empty;
                return null;
            })
        {
            Enabled = _ => NeedsStop() ?? (_target is NoPlayerTarget
                ? null
                : static m => m.Get(I18nKeys.TimelineHasPlayer)),
        });

        commands.Register(new EditorCommand(
            Id: "timeline.seek",
            Title: static m => m.Get(I18nKeys.CommandsTimelineSeek),
            Run: (_, args) =>
            {
                var to = JsonNodeHelpers.TryGetDouble(((JsonObject)args!)["time"], out var d) ? d : double.NaN;
                if (!double.IsFinite(to) || to < 0.0)
                    throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Invalid timeline time: {to}."));
                _playing = false;
                Seek(to);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = SeekArgsSchema,
            Enabled = _ => NeedsClip(),
        });

        commands.Register(new EditorCommand(
            Id: "timeline.assign-clip",
            Title: static m => m.Get(I18nKeys.CommandsTimelineAssignClip),
            Run: async (ctx, args) =>
            {
                if (_target is not PlayerTarget pt) return null;
                var clipRef = ((JsonObject)args!)["clip"]!.GetValue<string>();
                var read = await _options.Main.CallAsync("world.get_components", new JsonObject
                {
                    ["entity"] = pt.Player.DeepClone(),
                    ["components"] = JsonUtil.StringArray([PlayerComponent]),
                }) as JsonObject;
                var pObj = (read?["components"] as JsonObject)?[PlayerComponent] as JsonObject;
                var clipArr = pObj?["clip"] as JsonArray ?? [];
                var weightArr = pObj?["weight"] as JsonArray ?? [];
                var free = -1;
                for (var i = 0; i < clipArr.Count; i++)
                {
                    if (!JsonNodeHelpers.TryGetString(clipArr[i], out var c) || c.Length == 0)
                    {
                        free = i;
                        break;
                    }
                }
                if (free < 0) free = 0;

                var nextClips = new JsonArray();
                for (var i = 0; i < Math.Max(clipArr.Count, free + 1); i++)
                    nextClips.Add(i == free ? JsonValue.Create(clipRef) : (i < clipArr.Count ? clipArr[i]?.DeepClone() : null));

                var nextWeights = new JsonArray();
                for (var i = 0; i < weightArr.Count; i++)
                {
                    var w = JsonNodeHelpers.TryGetDouble(weightArr[i], out var dw) ? dw : 0.0;
                    nextWeights.Add((JsonNode?)JsonValue.Create(i == free && w == 0.0 ? 1.0 : w));
                }

                await ctx.CallAsync(_options.Main.Id, "world.mutate_components", new JsonObject
                {
                    ["entity"] = pt.Player.DeepClone(),
                    ["components"] = new JsonObject
                    {
                        [PlayerComponent] = new JsonObject
                        {
                            ["clip"] = nextClips,
                            ["weight"] = nextWeights,
                        },
                    },
                });
                _followed = string.Empty;
                return null;
            })
        {
            ParamsSchema = ClipArgsSchema,
            Enabled = _ => NeedsStop() ?? (_target is PlayerTarget
                ? null
                : static m => m.Get(I18nKeys.TimelineNoPlayerShown)),
            Ask = async ctx =>
            {
                var refs = await AllClipRefsAsync();
                var (picked, val) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
                    Placeholder: static m => m.Get(I18nKeys.CommandsSearchClips),
                    Items: ClipItems(refs)));
                return picked && val is not null ? (true, (JsonNode)val) : (false, null);
            },
        });
    }
}
