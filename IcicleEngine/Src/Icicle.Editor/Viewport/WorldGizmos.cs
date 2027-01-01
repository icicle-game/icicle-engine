using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Icicle.Editor.Viewport;

/// <summary>Lines that the Viewport draws for something in the World.</summary>
/// <param name="ReadAsync">Reads a row for each thing that has them; the Entities are the selected ones.</param>
/// <param name="ShapesJson">The <c>render.debug_draw</c> shapes of those rows; the Entities are the selected ones.</param>
/// <param name="Revision">Changes with what the rows depend on besides the World and the Selection.</param>
internal sealed record WorldGizmo(
    Func<AppSession, ulong[], Task<JsonArray>> ReadAsync,
    Func<JsonArray, ulong[], JsonArray> ShapesJson,
    Func<int>? Revision = null);

/// <summary>
/// Draws <see cref="WorldGizmo"/>s. They are read again when the World, the Selection or their revision changed. After a failure that may pass what
/// was read stays and is read again in the next frame; any other leaves only its own gizmo out until something changes.
/// </summary>
internal sealed class WorldGizmos
{
    private const int FramesPerRead = 4;

    /// <summary>Equal as long as the same lines are to be drawn.</summary>
    private readonly record struct Drawn(WorldGizmos By, ImmutableArray<JsonArray> Rows, ulong[] Selected, double[] Decals)
    {
        public bool Equals(Drawn other) => Rows == other.Rows && Selected.AsSpan().SequenceEqual(other.Selected) && Decals.AsSpan().SequenceEqual(other.Decals);
        public override int GetHashCode() => HashCode.Combine(Selected.Length, Decals.Length);
    }

    private readonly ImmutableArray<WorldGizmo> _gizmos;
    private readonly AppPoll _poll;
    // For each gizmo the same array while nothing in it changes: drawing makes the App step, after which all is read again.
    private ImmutableArray<JsonArray> _rows;
    private (AppSession App, long? Version, int Changes, ulong[] Selected, int Revision)? _read;
    private (AppSession App, long? Version, int Changes, ulong[] Selected, int Revision) _asked;
    private int _changes;
    private int _frames;

    public WorldGizmos(params ImmutableArray<WorldGizmo> gizmos)
    {
        _gizmos = gizmos;
        _poll = new AppPoll("viewport.gizmos", 0.0, ReadAsync);
        Forget();
    }

    /// <summary>Another World is shown.</summary>
    public void Forget()
    {
        _poll.Forget();
        _rows = [.. _gizmos.Select(static _ => new JsonArray())];
        _read = null;
    }

    /// <summary>The Editor knows more of the same World: a read that is under way may have missed it.</summary>
    public void Changed() => _changes++;

    /// <summary>Once per frame while they are to be seen.</summary>
    public void Frame(AppSession app, ulong[] selected, double now)
    {
        _asked = (app, app.ChangeVersion, _changes, selected, _gizmos.Sum(static gizmo => gizmo.Revision?.Invoke() ?? 0));
        // Nobody tells when an App without versions has changed.
        if (_asked.Version is null ? _frames++ % FramesPerRead == 0 : _asked != _read) _poll.Tick(now);
    }

    /// <param name="decals">The world matrices of the selected Decals, 12 numbers each: they follow a drag that is under way, which the App knows nothing of.</param>
    public void Draw(LayerLease layer, ImmutableArray<string> windows, ulong[] selected, double[] decals)
    {
        if (decals.Length == 0 && _rows.All(static rows => rows.Count == 0))
        {
            layer.Clear();
            return;
        }
        layer.Draw(windows, new Drawn(this, _rows, selected, decals), static drawn => new JsonArray(
        [
            .. drawn.By._gizmos.Zip(drawn.Rows, (gizmo, rows) => gizmo.ShapesJson(rows, drawn.Selected)).Append(VolumeGizmo.DecalShapesJson(drawn.Decals))
                .SelectMany(static shapes => shapes).Select(static shape => shape!.DeepClone()),
        ]));
    }

    private async Task<Action> ReadAsync()
    {
        var (asked, rows, whole) = (_asked, _rows, true);
        for (var i = 0; i < _gizmos.Length; i++)
        {
            try
            {
                var read = await _gizmos[i].ReadAsync(asked.App, asked.Selected);
                if (!JsonNode.DeepEquals(read, rows[i])) rows = rows.SetItem(i, read);
            }
            catch (Exception ex) when (AppSession.IsTransient(ex))
            {
                whole = false;
            }
            catch (Exception ex)
            {
                // As when an Entity is gone that leaves the Selection only with the next index.
                EditorAsync.ReportIfUnexpected("viewport.gizmos", ex);
                if (rows[i].Count > 0) rows = rows.SetItem(i, []);
            }
        }
        return () =>
        {
            _rows = rows;
            if (whole) _read = asked;
        };
    }
}
