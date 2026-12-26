using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Dnd;

/// <summary>Entity hit returned by viewport picking during a material drag.</summary>
public readonly record struct ViewportDropHit(ulong Entity, bool Derived);

public sealed record DropOptions(
    AppSession App,
    AssetCatalogue Assets,
    DropRunCommand Run,
    DropRunGroup Group,
    Action<Func<MessageCatalog, string>> Status,
    Action<EditorToast> Toast,
    Func<string> Folder,
    Func<UiSurface?> Surface,
    Func<DesignTokens?> Tokens);

/// <summary>
/// Handles OS file drops (<c>host.import_files</c>), placeable asset drops onto viewport cells
/// with 3D debug-draw markers, and material drops onto non-derived <c>icicle.MeshRenderer</c> entities.
/// Its outline and markers are leases on <see cref="DropOptions.App"/>, so a replaced App gets them again.
/// </summary>
public sealed class Drops
{
    public const double MarkerRadius = 0.25;

    private const string Owner = "drops";

    private sealed record HoverState(int Cell, double X, double Y, string? Material);

    private sealed record Marker(string Layer, ImmutableArray<string> Windows, MarkerKey Shape);

    private readonly record struct MarkerKey(double X, double Y, double Z, UiColor Color);

    private readonly DropOptions _options;
    private HoverState? _over;
    private (int Cell, ulong Entity)? _target;
    private string _targetAt = string.Empty;
    private (int Cell, ulong Entity)? _outlined;
    private ImmutableArray<string> _outlineWindows = [];
    private ulong[] _outlineEntities = [];
    private bool _targeting;
    private bool _picked;
    private ulong? _refused;
    private Marker? _marker;
    private readonly HashSet<string> _markedLayers = new(StringComparer.Ordinal);
    private string _markedAt = string.Empty;
    private bool _marking;

    public UiDrop Files { get; }

    public Drops(DropOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Files = new UiDrop(
            Accept: (payload, _) => DragPayloads.FilesOf(payload) is not null ? UiDropEffect.Copy : null,
            OnDrop: (payload, _, _) =>
            {
                if (DragPayloads.FilesOf(payload) is { } f)
                    EditorAsync.Track(ImportFilesAsync(f.Paths), "dnd.import_files");
            });
    }

    public async Task<IReadOnlyList<string>> ImportFilesAsync(IReadOnlyList<string> paths, string? folder = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        JsonObject? answer;
        try
        {
            answer = await _options.App.CallAsync("host.import_files", new JsonObject
            {
                ["paths"] = JsonUtil.StringArray(paths),
                ["folder"] = folder ?? _options.Folder(),
            }) as JsonObject;
        }
        catch (IcicleError ex) when (ex.Code == IcicleErrorCodes.MethodNotFound)
        {
            _options.Toast(new EditorToast(ToastKind.Error, static m => m.Get(I18nKeys.DndImportUnsupported)));
            return [];
        }
        catch (Exception ex)
        {
            var firstName = paths.Count > 0 ? _options.Assets.Split(Paths.BaseName(paths[0])).Stem : string.Empty;
            _options.Toast(new EditorToast(
                ToastKind.Error,
                m => m.Format(I18nKeys.DndImportFailed, ("name", firstName)),
                Detail: ex.Message));
            return [];
        }

        if (answer?["failed"] is JsonArray failedArr)
        {
            foreach (var item in failedArr)
            {
                if (item is not JsonObject fo) continue;
                var source = JsonNodeHelpers.TryGetString(fo["source"], out var s) ? s : string.Empty;
                var err = JsonNodeHelpers.TryGetString(fo["error"], out var e) ? e : string.Empty;
                var name = _options.Assets.Split(Paths.BaseName(source)).Stem;
                _options.Toast(new EditorToast(
                    ToastKind.Error,
                    m => m.Format(I18nKeys.DndImportFailed, ("name", name)),
                    Detail: err));
            }
        }

        var imported = new List<string>();
        if (answer?["imported"] is JsonArray impArr)
        {
            foreach (var item in impArr)
            {
                if (item is JsonObject io && JsonNodeHelpers.TryGetString(io["path"], out var p))
                    imported.Add(p);
            }
        }
        if (imported.Count > 0)
        {
            var count = imported.Count;
            _options.Status(m => m.Format(I18nKeys.DndImported, ("n", count)));
        }
        return imported;
    }

    public UiDrop Viewport(
        int cell,
        Func<double, double, Task<(double X, double Y, double Z)>> point,
        Action focus)
    {
        ArgumentNullException.ThrowIfNull(point);
        ArgumentNullException.ThrowIfNull(focus);
        return new UiDrop(
            Accept: (payload, at) =>
            {
                if (DragPayloads.FilesOf(payload) is not null) return UiDropEffect.Copy;
                var assets = DragPayloads.AssetsOf(payload);
                if (assets is null) return null;
                for (var i = 0; i < assets.Paths.Length; i++)
                {
                    if (assets.Kinds[i] == "icicle.material")
                    {
                        _over = new HoverState(cell, at.X, at.Y, assets.Paths[i]);
                        return _target is { } t && t.Cell == cell ? UiDropEffect.Copy : null;
                    }
                }
                if (!assets.Kinds.Any(DropRecipes.IsPlaceable)) return null;
                _over = new HoverState(cell, at.X, at.Y, null);
                return new UiDropAcceptance(UiDropEffect.Copy, HidePreview: true);
            },
            OnDrop: (payload, at, effect) =>
            {
                _ = effect;
                var material = _over?.Material;
                var drawn = _target;
                _over = null;
                if (material is not null)
                {
                    if (drawn is { } d)
                        EditorAsync.Track(ApplyMaterialAndFocusAsync(material, d.Entity, focus), "dnd.apply_material");
                    return;
                }
                var files = DragPayloads.FilesOf(payload);
                var assets = DragPayloads.AssetsOf(payload);
                EditorAsync.Track(DropAndPlaceAsync(files, assets, at, point, focus), "dnd.drop_place");
            });
    }

    public void Frame(
        Func<int, string> window,
        Func<int, double, double, Task<(double X, double Y, double Z)>> point,
        Func<int, double, double, Task<ViewportDropHit?>> hit)
    {
        var s = _options.Surface();
        var drag = s?.State.Drag;
        if (_over?.Material is not null)
        {
            var cellBox = s?.Tree.FindKey(string.Create(CultureInfo.InvariantCulture, $"viewport-cell-{_over.Cell}"));
            var inside = drag is not null && cellBox is not null &&
                drag.X >= cellBox.X && drag.Y >= cellBox.Y &&
                drag.X < cellBox.X + cellBox.Width && drag.Y < cellBox.Y + cellBox.Height;
            if (!inside) _over = null;
        }
        else if (_over is not null)
        {
            var key = drag?.TargetId is null ? null : s?.Tree.FindLayout(drag.TargetId)?.Node.Key;
            if (!string.Equals(key, string.Create(CultureInfo.InvariantCulture, $"viewport-cell-{_over.Cell}"), StringComparison.Ordinal))
                _over = null;
        }

        UpdateOutline(window, hit);
        if (_picked && s is not null)
        {
            _picked = false;
            s.Retarget();
        }

        var layer = _over is not null && _over.Material is null
            ? $"editor.drop:{window(_over.Cell)}"
            : null;
        if (_marker is { } marked && !string.Equals(marked.Layer, layer, StringComparison.Ordinal))
            _marker = null;
        if (_marker is { } shown) DrawMarker(shown);
        // Clearing every other marked layer each frame sends nothing once its clear went through, and sends it again after a transient failure.
        foreach (var stale in _markedLayers)
        {
            if (!string.Equals(stale, _marker?.Layer, StringComparison.Ordinal))
                _options.App.LeaseLayer(Owner, stale).Clear();
        }
        if (_over is null || layer is null || _marking) return;
        var sig = HoverSig(_over);
        if (_marker is not null && string.Equals(_markedAt, sig, StringComparison.Ordinal))
            return;

        _marking = true;
        EditorAsync.Track(DrawMarkerAsync(_over.Cell, _over.X, _over.Y, layer, sig, window, point), "dnd.draw_marker");
    }

    private async Task ApplyMaterialAndFocusAsync(string path, ulong entity, Action focus)
    {
        await _options.Run("assets.apply-material", new JsonObject { ["path"] = path, ["entity"] = entity });
        focus();
    }

    private async Task DropAndPlaceAsync(
        FilesDragData? files,
        AssetsDragData? assets,
        (double X, double Y) at,
        Func<double, double, Task<(double X, double Y, double Z)>> point,
        Action focus)
    {
        var worldPos = await point(at.X, at.Y);
        IReadOnlyList<string> paths = files is not null
            ? await ImportFilesAsync(files.Paths)
            : assets is not null ? assets.Paths : [];
        await PlaceAsync(paths, worldPos);
        focus();
    }

    private async Task PlaceAsync(IReadOnlyList<string> paths, (double X, double Y, double Z) at)
    {
        var placing = new List<string>();
        foreach (var path in paths)
        {
            var asset = _options.Assets.AssetOf(path);
            if (asset is not null && DropRecipes.IsPlaceable(asset.Kind))
                placing.Add(asset.Path);
        }
        if (placing.Count == 0) return;
        await _options.Group(static m => m.Get(I18nKeys.DndPlaceAsset), async run =>
        {
            foreach (var p in placing)
            {
                await run("assets.place", new JsonObject
                {
                    ["path"] = p,
                    ["at"] = Vec3Array(at.X, at.Y, at.Z),
                });
            }
        });
    }

    private void UpdateOutline(Func<int, string> window, Func<int, double, double, Task<ViewportDropHit?>> hit)
    {
        if (_over?.Material is null)
        {
            _target = null;
            _targetAt = string.Empty;
        }
        else if (!_targeting && !string.Equals(HoverSig(_over), _targetAt, StringComparison.Ordinal))
        {
            var cell = _over.Cell;
            var x = _over.X;
            var y = _over.Y;
            _targetAt = HoverSig(_over);
            _targeting = true;
            EditorAsync.Track(PickMaterialTargetAsync(cell, x, y, hit), "dnd.pick_target");
        }

        if (_target != _outlined)
        {
            _outlined = _target;
            _outlineWindows = _target is { } t ? [window(t.Cell)] : [];
            _outlineEntities = _target is { } e ? [e.Entity] : [];
        }
        var hoverColor = _options.Tokens()?.Color.Viewport.Hover ?? UiColor.White;
        _options.App.LeaseLayer(Owner, "drop").Highlight(_outlineWindows, _outlineEntities, 3, hoverColor);
    }

    private async Task PickMaterialTargetAsync(int cell, double x, double y, Func<int, double, double, Task<ViewportDropHit?>> hit)
    {
        ulong? valid = null;
        try
        {
            var h = await hit(cell, x, y);
            if (h is { } found)
            {
                if (found.Derived)
                {
                    if (_refused != found.Entity)
                    {
                        _options.Status(static m => m.Get(I18nKeys.DndMaterialInInstance));
                        _refused = found.Entity;
                    }
                }
                else
                {
                    _refused = null;
                    var read = await _options.App.CallAsync("world.get_components", new JsonObject
                    {
                        ["entity"] = found.Entity,
                        ["components"] = new JsonArray((JsonNode?)JsonValue.Create("icicle.MeshRenderer")),
                    }) as JsonObject;
                    if (read?["components"] is JsonObject comps && comps.ContainsKey("icicle.MeshRenderer"))
                        valid = found.Entity;
                }
            }
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("dnd.pick_target", ex);
            valid = null;
        }
        finally
        {
            _targeting = false;
            _picked = true;
            _target = _over?.Cell == cell && valid.HasValue ? (cell, valid.Value) : null;
        }
    }

    private async Task DrawMarkerAsync(
        int cell,
        double x,
        double y,
        string layer,
        string sig,
        Func<int, string> window,
        Func<int, double, double, Task<(double X, double Y, double Z)>> point)
    {
        try
        {
            var (px, py, pz) = await point(cell, x, y);
            var col = _options.Tokens()?.Color.Viewport.Hover ?? UiColor.White;
            var marker = new Marker(layer, [window(cell)], new MarkerKey(px, py, pz, col));
            _marker = marker;
            _markedAt = sig;
            DrawMarker(marker);
        }
        catch (Exception ex)
        {
            // Ignore transient pick errors; the next frame picks again.
            EditorAsync.ReportIfUnexpected("dnd.draw_marker", ex);
        }
        finally
        {
            _marking = false;
        }
    }

    private void DrawMarker(Marker marker)
    {
        _markedLayers.Add(marker.Layer);
        _options.App.LeaseLayer(Owner, marker.Layer).Draw(marker.Windows, marker.Shape, static k =>
        {
            JsonObject Axis(double dx, double dy, double dz) => new()
            {
                ["kind"] = "polyline",
                ["points"] = new JsonArray(
                    (JsonNode)Vec3Array(k.X - dx * MarkerRadius, k.Y - dy * MarkerRadius, k.Z - dz * MarkerRadius),
                    (JsonNode)Vec3Array(k.X + dx * MarkerRadius, k.Y + dy * MarkerRadius, k.Z + dz * MarkerRadius)),
                ["color"] = ColorArray(k.Color),
                ["width"] = 2,
            };
            return new JsonArray(
                (JsonNode)Axis(1, 0, 0),
                (JsonNode)Axis(0, 1, 0),
                (JsonNode)Axis(0, 0, 1),
                (JsonNode)new JsonObject
                {
                    ["kind"] = "arc",
                    ["center"] = Vec3Array(k.X, k.Y, k.Z),
                    ["x"] = Vec3Array(MarkerRadius, 0, 0),
                    ["y"] = Vec3Array(0, 0, MarkerRadius),
                    ["color"] = ColorArray(k.Color),
                    ["width"] = 2,
                });
        });
    }

    private static string HoverSig(HoverState h) =>
        string.Create(CultureInfo.InvariantCulture, $"{h.Cell}|{h.X:R}|{h.Y:R}|{h.Material}");

    private static JsonArray Vec3Array(double x, double y, double z) => new(
        (JsonNode?)JsonValue.Create(x),
        (JsonNode?)JsonValue.Create(y),
        (JsonNode?)JsonValue.Create(z));

    private static JsonArray ColorArray(UiColor c) => new(
        (JsonNode?)JsonValue.Create(c.R),
        (JsonNode?)JsonValue.Create(c.G),
        (JsonNode?)JsonValue.Create(c.B),
        (JsonNode?)JsonValue.Create(c.A));

}
