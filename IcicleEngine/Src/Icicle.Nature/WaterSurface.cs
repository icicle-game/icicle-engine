using System.Numerics;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Render.Materials;
using Icicle.Render.Pools;

namespace Icicle.Nature;

/// <summary>Draws the surfaces of one GPU session. They are no Entities: how many squares there are depends on the Cameras, which must not change the World.</summary>
internal sealed class WaterSurface(InstancePool instances, MaterialTable materials, GeometryMesh square) : IResource<WaterSurface>
{
    public static ResourceDefinition<WaterSurface> Definition { get; } = ResourceDefinition.DefineObject<WaterSurface>("icicle.water.surface", state: false);

    /// <summary>The Material of a Water, the square drawn with it, and what it was made from.</summary>
    private sealed class Look(GeometryMesh square, int slot, WaterBody of)
    {
        public int Slot { get; } = slot;
        public ResolvedMesh Square { get; } = new(square, [(uint)slot]);
        public WaterBody Of { get; } = of;
    }

    /// <summary>The squares of one Water in one View, and by what number they are drawn. Numbers without one lie out of everybody's sight, so that the number of Clusters stays the same.</summary>
    private sealed class Drawn
    {
        public required InstanceOwner Owner { get; init; }
        public required Look Look { get; set; }
        public Vector3? Eye { get; set; }
        public Dictionary<WaterTile, int> Squares { get; } = [];
        public Stack<int> Free { get; } = [];
    }

    private readonly Dictionary<Entity, Look> _looks = [];
    private readonly Dictionary<(string View, Entity Water), Drawn> _drawn = [];
    private readonly List<WaterTile> _tiles = [];
    private readonly HashSet<WaterTile> _wanted = [];
    private readonly List<WaterTile> _gone = [];

    /// <summary>How many squares were drawn at last, in all Views.</summary>
    public int Squares => _drawn.Values.Sum(static drawn => drawn.Squares.Count);

    public void Show(IReadOnlyList<WaterBody> bodies, IReadOnlyList<CameraView> views)
    {
        var shown = bodies.Where(static body => body.IsShown).ToDictionary(static body => body.Entity);
        foreach (var (entity, look) in _looks)
        {
            if (shown.ContainsKey(entity)) continue;
            materials.Remove(look.Slot);
            _looks.Remove(entity);
        }
        foreach (var (entity, body) in shown)
        {
            if (!_looks.TryGetValue(entity, out var look)) _looks[entity] = new(square, materials.Add(WaterShader.MaterialOf(body)), body);
            else if (!look.Of.IsLike(body))
            {
                materials.Set(look.Slot, WaterShader.MaterialOf(body));
                _looks[entity] = new(square, look.Slot, body);
            }
        }

        var solid = views.Where(static view => view.Path.Kind == RenderPathKind.Scene3D).ToDictionary(static view => view.Id);
        foreach (var (place, drawn) in _drawn)
        {
            if (solid.ContainsKey(place.View) && shown.ContainsKey(place.Water)) continue;
            instances.Free(drawn.Owner);
            _drawn.Remove(place);
        }
        foreach (var view in solid.Values)
        foreach (var look in _looks.Values) Show(view, look);
    }

    private void Show(CameraView view, Look look)
    {
        var body = look.Of;
        var eye = view.Eye;
        var isNew = !_drawn.TryGetValue((view.Id, body.Entity), out var drawn);
        drawn ??= _drawn[(view.Id, body.Entity)] = new Drawn { Owner = instances.NewPartOf(body.Entity), Look = look };
        var again = isNew || drawn.Look != look;
        if (!again && drawn.Eye == eye) return;
        (drawn.Look, drawn.Eye) = (look, eye);

        var cell = WaterShader.CellOf(body.Water);
        WaterRings.Select(body.Local(eye.X, eye.Z), eye.Y - body.Center.Y, body.IsSea ? null : body.Half, cell, _tiles);
        if (again || _tiles.Count > drawn.Squares.Count + drawn.Free.Count)
        {
            drawn.Squares.Clear();
            drawn.Free.Clear();
            var room = (int)BitOperations.RoundUpToPowerOf2((uint)_tiles.Count + 32u);
            if (!instances.Reserve(drawn.Owner, look.Square, room))
            {
                drawn.Eye = null;
                return;
            }
            instances.ShowOnlyIn(drawn.Owner, view.Id);
            for (var i = room - 1; i >= 0; i--)
            {
                drawn.Free.Push(i);
                Place(drawn, i, null, cell);
            }
        }

        _wanted.Clear();
        _wanted.UnionWith(_tiles);
        _gone.Clear();
        foreach (var tile in drawn.Squares.Keys)
        {
            if (!_wanted.Contains(tile)) _gone.Add(tile);
        }
        foreach (var tile in _gone)
        {
            drawn.Squares.Remove(tile, out var number);
            drawn.Free.Push(number);
            Place(drawn, number, null, cell);
        }
        foreach (var tile in _tiles)
        {
            if (drawn.Squares.ContainsKey(tile)) continue;
            var number = drawn.Squares[tile] = drawn.Free.Pop();
            Place(drawn, number, tile, cell);
        }
    }

    private void Place(Drawn drawn, int number, WaterTile? tile, float cell)
    {
        var body = drawn.Look.Of;
        var size = tile is { } t ? MathF.ScaleB(cell, t.Level) : cell;
        var middle = tile is { } of ? (new Vector2(of.X, of.Z) + new Vector2(0.5f)) * size * WaterRings.Cells : new Vector2(1e30f);
        var (along, across) = (body.Along, new Vector2(-body.Along.Y, body.Along.X));
        var at = new Vector2(body.Center.X, body.Center.Z) + along * middle.X + across * middle.Y;
        ReadOnlySpan<float> world =
        [
            along.X * size, 0f, across.X * size, at.X,
            0f, 1f, 0f, body.Center.Y,
            along.Y * size, 0f, across.Y * size, at.Y,
        ];
        instances.Place(drawn.Owner, number, drawn.Look.Square, world, new InstanceLook
        {
            Flags = InstancePool.FlagWithoutDecals | (body.IsSea ? InstancePool.FlagPastFar : 0u),
        });
    }
}
