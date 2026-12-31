using System.Numerics;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;

namespace Icicle.Nature;

/// <summary>Keeps an Entity for every plant with a trunk, on the whole ground: one can bump into them, so they must not depend on where a camera is.</summary>
internal sealed class PlantTrunks(bool solid) : IResource<PlantTrunks>, IGoesBack
{
    public static ResourceDefinition<PlantTrunks> Definition { get; } = ResourceDefinition.DefineObject<PlantTrunks>("icicle.plants.trunks", state: false);

    private const int Square = TerrainField.BlockSize;

    // Never changed, only replaced. A tree that is gone, though its square is as it was planted, was felled by the game and stays gone.
    private Dictionary<Entity, PlantedGround> _planted = [];
    private readonly List<Plant> _plants = [];

    public static SystemDefinition UpdateSystem { get; } = SystemDefinition.Define(
        "icicle.plants.trunks",
        on: CoreSchedules.First,
        after: [TerrainGround.UpdateSystem.Id],
        @in: [TransformPlugin.GenerateSetId],
        edit: EditPolicy.Run,
        pinned: true,
        run: static (World world, PlantTrunks trunks) => trunks.Update(world));

    object IGoesBack.Capture() => _planted;

    void IGoesBack.GoBack(object image) => _planted = (Dictionary<Entity, PlantedGround>)image;

    private void Update(World world)
    {
        var grounds = PlantedGround.Collect(world);
        if (grounds.Count == 0 && _planted.Count == 0) return;
        var changed = grounds.Count != _planted.Count || grounds.Exists(ground => !_planted.TryGetValue(ground.Entity, out var before) ||
            !(ReferenceEquals(before.Plants, ground.Plants) && ReferenceEquals(before.Ground, ground.Ground) && before.At == ground.At && before.State == ground.State));
        if (!changed) return;

        var standing = new Dictionary<PlantTrunk, List<Entity>>();
        foreach (var (entity, trunk) in Query<PlantTrunk>.In(world))
        {
            if (!standing.TryGetValue(trunk, out var square)) standing[trunk] = square = [];
            square.Add(entity);
        }
        var assets = world.Resource<AssetStore>();
        foreach (var ground in grounds)
        {
            var isKnown = _planted.TryGetValue(ground.Entity, out var before) && before.At == ground.At && before.Plants.Kinds.SequenceEqual(ground.Plants.Kinds);
            for (var kind = 0; kind < ground.Plants.Kinds.Count; kind++)
            {
                if (ground.Plants.Kinds[kind].Trunk is null) continue;
                var across = ground.Plants.Size / Square / 2;
                for (var z = -across; z < across; z++)
                for (var x = -across; x < across; x++)
                {
                    var place = new PlantTrunk { Of = ground.Entity, Kind = kind, X = x, Z = z };
                    if (standing.Remove(place, out var old) && ground.State != before.State) old.ForEach(tree => world.Set(tree, ground.Shown()));
                    if (!isKnown || !ground.StandsAsIn(before, kind, x * Square, z * Square, Square)) Plant(world, assets, ground, place, old ?? []);
                }
            }
        }
        foreach (var gone in standing.Values.SelectMany(static square => square)) world.Despawn(gone);
        _planted = grounds.ToDictionary(static ground => ground.Entity);
    }

    /// <summary>Makes a square as it should be; one that already is, as after a step back in time, keeps its Entities.</summary>
    private void Plant(World world, AssetStore assets, in PlantedGround ground, PlantTrunk place, List<Entity> old)
    {
        var kind = ground.Plants.Kinds[place.Kind];
        _plants.Clear();
        PlantScatter.Fill(ground.Ground, ground.Plants, place.Kind, place.X * Square, place.Z * Square, Square, _plants);
        if (_plants.Count == 0 && old.Count == 0) return;
        var (mesh, material) = PlantShapes.Load(assets, kind);
        var renderer = new MeshRenderer { Mesh = mesh, Material = material };
        var trunk = kind.Trunk!;
        // Half of the capsule is in the ground, for a Collider is around its Entity.
        var collider = new Collider { Shape = ColliderShapeKind.Capsule, Radius = trunk.Radius, HalfHeight = MathF.Max(trunk.Height - trunk.Radius, 0f) };
        var at = ground.At;
        Transform Of(Plant plant) => new(at + plant.At, plant.Turn, new Vector3(plant.Size));
        if (old.Count == _plants.Count && !old.Index().Any(tree =>
                !world.Get<Transform>(tree.Item).Equals(Of(_plants[tree.Index])) || !world.Get<MeshRenderer>(tree.Item).Equals(renderer) || (solid && !world.Get<Collider>(tree.Item).Equals(collider)))) return;
        foreach (var tree in old) world.Despawn(tree);
        foreach (var plant in _plants)
        {
            if (solid) world.Spawn(new Generated(), Of(plant), renderer, ground.Shown(), place, new RigidBody { Kind = RigidBodyKind.Static }, collider);
            else world.Spawn(new Generated(), Of(plant), renderer, ground.Shown(), place);
        }
    }
}
