using System.Numerics;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.VisibilityBuffer;

namespace Icicle.Nature;

/// <summary>Draws the surfaces of one GPU session. They are no Entities: how many squares there are depends on the Cameras, which must not change the World.</summary>
internal sealed class WaterSurface(InstancePool instances, MaterialTable materials, GeometryMesh square) : IResource<WaterSurface>
{
    public static ResourceDefinition<WaterSurface> Definition { get; } = ResourceDefinition.DefineObject<WaterSurface>("icicle.water.surface", state: false);

    // Entities the World makes have keys without the first bit.
    private const ulong NoEntity = 1UL << 63;

    /// <summary>The Material of a Water, and what it was made from.</summary>
    private sealed class Look(int slot, WaterBody of)
    {
        public int Slot { get; } = slot;
        public WaterBody Of { get; } = of;
    }

    /// <summary>The squares of one Water in one View. Slots without one lie out of everybody's sight, so that the number of Clusters stays the same.</summary>
    private sealed class Drawn
    {
        public required ulong Key { get; set; }
        public required Look Look { get; set; }
        public Vector3? Eye { get; set; }
        public Dictionary<WaterTile, int> Slots { get; } = [];
        public Stack<int> Free { get; } = [];
    }

    private readonly Dictionary<Entity, Look> _looks = [];
    private readonly Dictionary<(string View, Entity Water), Drawn> _drawn = [];
    private readonly List<WaterTile> _tiles = [];
    private readonly HashSet<WaterTile> _wanted = [];
    private readonly List<WaterTile> _gone = [];
    private ulong _keys = NoEntity;

    /// <summary>How many squares were drawn at last, in all Views.</summary>
    public int Squares => _drawn.Values.Sum(static drawn => drawn.Slots.Count);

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
            if (!_looks.TryGetValue(entity, out var look)) _looks[entity] = new(materials.Add(WaterShader.MaterialOf(body)), body);
            else if (!look.Of.IsLike(body))
            {
                materials.Set(look.Slot, WaterShader.MaterialOf(body));
                _looks[entity] = new(look.Slot, body);
            }
        }

        var solid = views.Where(static view => view.Path.Id is ForwardPlusRenderer.PathId or VisibilityBufferRenderer.PathId).ToDictionary(static view => view.Id);
        foreach (var (place, drawn) in _drawn)
        {
            if (solid.ContainsKey(place.View) && shown.ContainsKey(place.Water)) continue;
            instances.Free(drawn.Key);
            _drawn.Remove(place);
        }
        foreach (var view in solid.Values)
        foreach (var look in _looks.Values) Show(view, look);
    }

    private void Show(CameraView view, Look look)
    {
        var body = look.Of;
        var eye = new Vector3(view.Transform[3], view.Transform[7], view.Transform[11]);
        var isNew = !_drawn.TryGetValue((view.Id, body.Entity), out var drawn);
        drawn ??= _drawn[(view.Id, body.Entity)] = new Drawn { Key = ++_keys, Look = look };
        // Another Scene empties the pool.
        var again = isNew || drawn.Look != look || instances.SlotsOf(drawn.Key) is null;
        if (!again && drawn.Eye == eye) return;
        (drawn.Look, drawn.Eye) = (look, eye);

        var cell = WaterShader.CellOf(body.Water);
        WaterRings.Select(body.Local(eye.X, eye.Z), eye.Y - body.Center.Y, body.IsSea ? null : body.Half, cell, _tiles);
        if (again || _tiles.Count > instances.SlotsOf(drawn.Key)!.Value.Count)
        {
            instances.Free(drawn.Key);
            drawn.Slots.Clear();
            drawn.Free.Clear();
            var room = (int)BitOperations.RoundUpToPowerOf2((uint)_tiles.Count + 32u);
            var first = instances.Allocate(drawn.Key, room);
            instances.ShowOnlyIn(drawn.Key, view.Id);
            for (var i = room - 1; i >= 0; i--)
            {
                drawn.Free.Push(first + i);
                Write(first + i, look, null, cell);
            }
        }

        _wanted.Clear();
        _wanted.UnionWith(_tiles);
        _gone.Clear();
        foreach (var tile in drawn.Slots.Keys)
        {
            if (!_wanted.Contains(tile)) _gone.Add(tile);
        }
        foreach (var tile in _gone)
        {
            drawn.Slots.Remove(tile, out var slot);
            drawn.Free.Push(slot);
            Write(slot, look, null, cell);
        }
        foreach (var tile in _tiles)
        {
            if (drawn.Slots.ContainsKey(tile)) continue;
            var slot = drawn.Slots[tile] = drawn.Free.Pop();
            Write(slot, look, tile, cell);
        }
    }

    private void Write(int slot, Look look, WaterTile? tile, float cell)
    {
        var body = look.Of;
        var size = tile is { } t ? MathF.ScaleB(cell, t.Level) : cell;
        var middle = tile is { } of ? (new Vector2(of.X, of.Z) + new Vector2(0.5f)) * size * WaterRings.Cells : new Vector2(1e30f);
        var (along, across) = (body.Along, new Vector2(-body.Along.Y, body.Along.X));
        var at = new Vector2(body.Center.X, body.Center.Z) + along * middle.X + across * middle.Y;
        instances.Write(slot, new InstanceRecord
        {
            World =
            [
                along.X * size, 0f, across.X * size, at.X,
                0f, 1f, 0f, body.Center.Y,
                along.Y * size, 0f, across.Y * size, at.Y,
            ],
            // Around the corners, and the cell that a vertex may slide away.
            Bounds = [0f, 0f, 0f, MathF.Sqrt(2f) * (0.5f * WaterRings.Cells + 1f)],
            FirstCluster = (uint)square.Sections[0].FirstCluster,
            ClusterCount = 1u,
            Material = (uint)look.Slot,
            Flags = InstancePool.FlagWithoutDecals | (body.IsSea ? InstancePool.FlagPastFar : 0u),
            DeformVertexBase = (uint)square.VertexBase,
            StaticVertexBase = (uint)square.StaticVertexBase,
        });
    }
}
