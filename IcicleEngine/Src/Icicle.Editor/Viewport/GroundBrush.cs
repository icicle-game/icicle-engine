using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dnd;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Viewport;

/// <summary>
/// The round brush of the Viewport, which shapes the selected Terrain and paints its plants. It works on the files; the App shows each step of a
/// stroke, and the end of one writes the file as one step of Undo.
/// </summary>
internal sealed class GroundBrush(GroundFiles files, AssetCatalogue assets, Action<EditorToast> toast, Action rebuild)
{
    public const string Terrain = "icicle.Terrain";
    private const string Planted = "icicle.Plants";
    public const string Plant = "plant";

    /// <summary>The tools, with what each one looks like in a square of 16.</summary>
    public static readonly ImmutableArray<(string Id, string TitleKey, IReadOnlyList<UiVectorStroke> Look)> Tools =
    [
        ("raise", "toolRaise", [Line((1.5, 13), (4.5, 12.4), (6, 9.5), (8, 7.5), (10, 9.5), (11.5, 12.4), (14.5, 13)), Line((8, 4.8), (8, 1.2)), Line((6.2, 2.9), (8, 1.1), (9.8, 2.9))]),
        ("lower", "toolLower", [Line((1.5, 8), (4.5, 8.6), (6, 11.5), (8, 13.5), (10, 11.5), (11.5, 8.6), (14.5, 8)), Line((8, 2), (8, 8.4)), Line((6.2, 6.7), (8, 8.5), (9.8, 6.7))]),
        ("smooth", "toolSmooth", [Line((1.5, 5.5), (3.6, 3.2), (5.8, 7.4), (8, 3.2), (10.2, 7.4), (12.4, 3.2), (14.5, 5.5)), Line((1.5, 12.5), (4, 11.6), (6.6, 11.5), (9.4, 12.5), (12, 12.4), (14.5, 11.5))]),
        ("level", "toolLevel", [Line((1.5, 10.5), (14.5, 10.5)), Line((8, 1.8), (8, 7.2)), Line((6.1, 5.4), (8, 7.3), (9.9, 5.4)), Line((4, 13.5), (12, 13.5))]),
        (Plant, "toolPlant", [Line((8, 14), (8, 7.5)), Line((8, 9), (7.4, 6.4), (5.4, 4.6), (2.2, 4), (2.8, 6.8), (4.8, 8.6), (8, 9)), Line((8, 7), (8.5, 4.6), (10.4, 2.8), (13.8, 2.2), (13.2, 5), (11.2, 6.8), (8, 7))]),
    ];

    public static readonly ImmutableArray<double> Radii = [1, 2, 4, 8, 16, 32, 64, 128];
    public static readonly ImmutableArray<double> Strengths = [10, 25, 50, 75, 100];
    private const double SmallestRadius = 0.5;

    private const double RingStroke = 1.5;
    private const int RingPoints = 72;
    // A click is a dab as long as this.
    private const float ClickSeconds = 0.1f;

    private static UiVectorStroke Line(params (double X, double Y)[] points) => new(points, Width: 1.4);

    /// <summary>The selected Terrain: its files and where its middle is.</summary>
    private sealed record Place(ulong Entity, string Terrain, string? Plants, Vector3 At);

    private readonly record struct Seen(AppSession App, long? Version, ulong Entity);

    /// <summary>What the ring is drawn from.</summary>
    internal readonly record struct Ring(TerrainField Ground, Vector3 At, Vector2 Center, double Radius, UiColor Color);

    private Place? _place;
    private Seen? _read;
    private bool _reading;
    private Stroke? _stroke;
    private int _kind;

    public double Radius { get; private set; } = 8.0;
    /// <summary>From above 0 to 1.</summary>
    public double Strength { get; private set; } = 0.5;

    private AssetDocument<TerrainField>? Ground => _place is { } place ? files.Terrains.At(place.Terrain) : null;
    private AssetDocument<PlantField>? Paint => _place?.Plants is { } path ? files.Plants.At(path) : null;

    /// <summary>Whether a Terrain is selected whose file can be changed here.</summary>
    public bool HasGround => Ground is { Editable: true, HasDoc: true };
    public IReadOnlyList<PlantKind> Kinds => Paint is { Editable: true, Doc: { } plants } ? plants.Kinds : [];
    public int Kind => Math.Clamp(_kind, 0, Math.Max(Kinds.Count - 1, 0));
    public bool IsPainting => _stroke is { Active: true };

    public void SetRadius(double meters) => Radius = Math.Clamp(meters, SmallestRadius, TerrainField.MaxBrushRadius);
    public void SetStrength(double share) => Strength = Math.Clamp(share, 0.01, 1.0);
    public void SetKind(int kind) => _kind = kind;

    /// <summary>The next radius up or down: a quarter more or less, in round numbers.</summary>
    public void Grow(int steps)
    {
        var next = Radius * Math.Pow(1.25, steps);
        var round = next < 2.0 ? 0.1 : next < 10.0 ? 0.5 : next < 50.0 ? 1.0 : 5.0;
        SetRadius(Math.Round(next / round) * round);
    }

    /// <summary>Once a frame: which Terrain is selected, and whether anything else is.</summary>
    public bool Follow(AppSession app, ulong? selected)
    {
        if (IsPainting) return true;
        var isGround = selected is { } entity && app.LastIndex?.ComponentsOf(entity).Contains(Terrain) == true;
        if (!isGround)
        {
            if (_place is not null) rebuild();
            (_place, _read) = (null, null);
            return selected is { } other && app.LastIndex?.ComponentsOf(other).IsEmpty == true;
        }
        var seen = new Seen(app, app.ChangeVersion, selected!.Value);
        // An App that does not say when it changed is asked again and again.
        if ((_read != seen || seen.Version is null) && !_reading)
        {
            (_read, _reading) = (seen, true);
            EditorAsync.Track(ReadAsync(app, selected.Value), "viewport.read_ground");
        }
        Ground?.Frame();
        Paint?.Frame();
        return true;
    }

    private async Task ReadAsync(AppSession app, ulong entity)
    {
        try
        {
            var read = await app.CallAsync("world.get_components", new JsonObject { ["entity"] = entity, ["components"] = JsonUtil.StringArray([Terrain, Planted]) });
            string? File(string component, string field) =>
                JsonNodeHelpers.TryGetString(read?["components"]?[component]?[field], out var reference) && reference.Length > 0 ? assets.PathOf(reference) : null;
            var at = await app.PlaceAsync(entity);
            var place = File(Terrain, "heights") is { } terrain && at is not null && TerrainField.Refusal(at) is null ? new Place(entity, terrain, File(Planted, "paint"), new(at[3], at[7], at[11])) : null;
            if (place == _place) return;
            _place = place;
            rebuild();
        }
        finally
        {
            _reading = false;
        }
    }

    public void Forget() => (_place, _read) = (null, null);

    /// <summary>Where a ray meets the ground, seen from its middle.</summary>
    public Vector2? Hit(DropRay ray)
    {
        if (Ground?.Doc is not { } field) return null;
        var (origin, way) = (new Vector3((float)ray.Origin.X, (float)ray.Origin.Y, (float)ray.Origin.Z) - _place!.At, Vector3.Normalize(new((float)ray.Dir.X, (float)ray.Dir.Y, (float)ray.Dir.Z)));
        return field.Raycast(origin, way) is { } distance ? new Vector2(origin.X, origin.Z) + distance * new Vector2(way.X, way.Z) : null;
    }

    /// <summary>Begins a stroke of <paramref name="tool"/>; <paramref name="reverse"/> does the opposite, where there is one.</summary>
    public void Begin(string tool, bool reverse, Vector2 at, UndoStack undo)
    {
        var (radius, strength) = ((float)Radius, (float)Strength);
        var sign = reverse ? -1f : 1f;
        UndoLabel label = m => m.Get("viewport", Tools.First(t => t.Id == tool).TitleKey);
        if (tool == Plant)
        {
            if (Paint is not { HasFile: true, Doc: { } field } paint || field.Kinds.Count == 0) return;
            var kind = Kind;
            // Ground that was made larger has room for more.
            var size = Math.Max(field.Size, Ground!.Doc!.Size);
            _stroke = new Stroke<PlantField>(paint, label, undo, toast, (now, center, seconds) => now.WithSize(size).Paint(kind, center, radius, sign * strength * 4f * seconds));
        }
        else
        {
            if (Ground is not { HasFile: true, Doc: { } field } ground) return;
            var height = field.HeightAt(at.X, at.Y);
            // A hill grows at the same pace whatever its size is.
            var pace = 0.25f * radius * strength * (tool == "lower" ? -sign : sign);
            _stroke = new Stroke<TerrainField>(ground, label, undo, toast, (now, center, seconds) => tool switch
            {
                "smooth" => now.Smooth(center, radius, Math.Min(10f * strength * seconds, 1f)),
                "level" => now.Level(center, radius, height, Math.Min(6f * strength * seconds, 1f)),
                _ => now.Raise(center, radius, pace * seconds),
            });
        }
        _stroke.Go(at, radius, ClickSeconds);
    }

    /// <summary>Goes on with the stroke to where the pointer is now.</summary>
    public void Go(Vector2 at, double seconds)
    {
        if (IsPainting && seconds > 0.0) _stroke!.Go(at, (float)Radius, (float)Math.Min(seconds, 0.1));
    }

    public Task EndAsync()
    {
        var stroke = _stroke;
        _stroke = null;
        return stroke?.EndAsync() ?? Task.CompletedTask;
    }

    public Task CancelAsync()
    {
        var stroke = _stroke;
        _stroke = null;
        return stroke?.CancelAsync() ?? Task.CompletedTask;
    }

    /// <summary>The ring that shows how far the brush reaches.</summary>
    public Ring? RingAt(Vector2 center, UiColor color) => Ground?.Doc is { } field ? new Ring(field, _place!.At, center, Radius, color) : null;

    /// <summary>
    /// The <c>render.debug_draw</c> shapes of a ring on the ground: faint where plants or a hill hide it.
    /// </summary>
    public static JsonArray ShapesJson(Ring ring)
    {
        var color = ColorMath.LinearColor(ring.Color);
        Vec3D On(Vector2 at) => new(ring.At.X + at.X, ring.At.Y + ring.Ground.HeightAt(at.X, at.Y) + 0.03, ring.At.Z + at.Y);
        Vec3D[] edge = [.. Enumerable.Range(0, RingPoints).Select(i =>
        {
            var (sin, cos) = Math.SinCos(i * Math.Tau / RingPoints);
            return On(ring.Center + new Vector2((float)(cos * ring.Radius), (float)(sin * ring.Radius)));
        })];
        double[] With(double alpha) => [color.R, color.G, color.B, alpha];
        return
        [
            VolumeGizmo.Polyline(edge, closed: true, RingStroke, With(0.3), depthTest: false),
            VolumeGizmo.Polyline(edge, closed: true, RingStroke, With(0.8), depthTest: true),
        ];
    }

    private abstract class Stroke
    {
        private Vector2? _last;

        public abstract bool Active { get; }

        /// <summary>Dabs along the way since the last time, so close that a fast stroke has no gaps.</summary>
        public void Go(Vector2 at, float radius, float seconds)
        {
            var from = _last ?? at;
            var steps = Math.Clamp((int)MathF.Ceiling(Vector2.Distance(from, at) / (0.25f * radius)), 1, 64);
            for (var i = 1; i <= steps; i++) Dab(Vector2.Lerp(from, at, (float)i / steps), seconds / steps);
            _last = at;
            Show();
        }

        protected abstract void Dab(Vector2 at, float seconds);
        protected abstract void Show();
        public abstract Task EndAsync();
        public abstract Task CancelAsync();
    }

    private sealed class Stroke<T>(AssetDocument<T> document, UndoLabel label, UndoStack undo, Action<EditorToast> toast, Func<T, Vector2, float, T> dab) : Stroke
        where T : class
    {
        private readonly UndoableDrag<T> _drag = new(new DragTarget<T>(label, undo,
            Preview: (now, _) =>
            {
                document.Preview(now);
                return Task.CompletedTask;
            },
            Write: (now, group) => document.CommitAsync(now, group),
            Revert: document.RevertAsync,
            Toast: toast));
        private T _shown = document.Doc!;
        private T _now = document.Doc!;

        public override bool Active => _drag.Active;

        protected override void Dab(Vector2 at, float seconds) => _now = dab(_now, at, seconds);

        protected override void Show()
        {
            if (ReferenceEquals(_shown, _now)) return;
            _shown = _now;
            _drag.Move(_now);
        }

        public override Task EndAsync() => _drag.ReleaseAsync();
        public override Task CancelAsync() => _drag.CancelAsync();
    }
}
