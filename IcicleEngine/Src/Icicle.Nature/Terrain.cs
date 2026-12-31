using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;

namespace Icicle.Nature;

/// <summary>Ground with hills and valleys, painted with the brush of the Viewport. Its Entity may be moved, but not turned or scaled. A static RigidBody and a Collider of the shape heightField beside it make it solid.</summary>
[IcicleComponent("icicle.Terrain", Track = true, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct Terrain
{
    /// <summary>The heights of the ground, around the Entity in the middle. While another file loads, the old ground stays.</summary>
    [IcicleField(AssetKind = "icicle.terrain")]
    public AssetHandle Heights;

    /// <summary>Material of the ground. Its texture coordinates count meters: a UV Scale of 0.25 repeats a texture every 4 m.</summary>
    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle Material;
}

/// <summary>A square of 64 by 64 meters of the <see cref="Terrain"/> that is the parent of its Entity.</summary>
[IcicleComponent("icicle.TerrainTile", Derived = true)]
public partial struct TerrainTile
{
    /// <summary>The number of the square along X, from the edge.</summary>
    public int X;

    /// <summary>The number of the square along Z, from the edge.</summary>
    public int Z;
}

/// <summary>Keeps an Entity with a mesh for each tile of every <see cref="Terrain"/>, and gives the heights to its Collider.</summary>
internal sealed class TerrainGround(bool solid) : IResource<TerrainGround>
{
    public static ResourceDefinition<TerrainGround> Definition { get; } = ResourceDefinition.DefineObject<TerrainGround>("icicle.terrain.ground", state: false);

    /// <summary>What an Entity shows now.</summary>
    private sealed record Shown(uint Material, string Name, TerrainField Field);

    private readonly Dictionary<Entity, Shown> _shown = [];
    /// <summary>The heights that the meshes of each file are made from, and how many of them there are along a side.</summary>
    private readonly Dictionary<string, (TerrainField Field, int Across)> _baked = new(StringComparer.Ordinal);
    private Dictionary<Entity, string> _refused = [];
    private int _replacements;
    private bool _hasColliders;

    /// <summary>In Edit Mode too, where the ground is painted.</summary>
    public static SystemDefinition UpdateSystem { get; } = SystemDefinition.Define(
        "icicle.terrain.ground",
        on: CoreSchedules.First,
        after: [AssetStore.ApplySystemId, SceneCodec.SpawnSceneInstancesSystemId],
        edit: EditPolicy.Run,
        pinned: true,
        run: static (World world, TerrainGround ground, AssetStore assets, SystemLogger log) => ground.Update(world, assets, log));

    private void Update(World world, AssetStore assets, SystemLogger log)
    {
        var terrains = new List<(Entity Entity, Terrain Terrain)>();
        foreach (var (entity, terrain) in Query<Terrain>.In(world)) terrains.Add((entity, terrain));
        if (terrains.Count == 0 && _baked.Count == 0 && !_hasColliders && _replacements == world.Replacements) return;
        // What a Scene that was put in place of another brought along has to be looked at again.
        if (_replacements != world.Replacements) _shown.Clear();
        _replacements = world.Replacements;

        var refused = new Dictionary<Entity, string>();
        var stays = new HashSet<Entity>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var solids = new Dictionary<Entity, HeightField>();
        foreach (var (entity, terrain) in terrains)
        {
            if (Refusal(TransformMath.CurrentGlobalMatrix(world, entity)) is { } reason)
            {
                refused[entity] = reason;
                if (_refused.GetValueOrDefault(entity) != reason)
                    log.Warn($"The Terrain of an Entity is left out: {reason}.", new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(entity) });
                continue;
            }
            var now = _shown.GetValueOrDefault(entity);
            var isLoading = assets.GetState(terrain.Heights) == AssetState.Loading;
            if (now is not null && isLoading)
            {
                stays.Add(entity);
                used.Add(now.Name);
            }
            var data = assets.GetData<TerrainField>(terrain.Heights);
            if (solid && (data is not null || isLoading) && world.TryGet(entity, out Collider collider) && collider.Shape == ColliderShapeKind.HeightField)
                solids[entity] = new(data ?? now?.Field);
            if (data is not { } field) continue;
            stays.Add(entity);
            // Ground that a game made has a "#" of its own, and a name may hold only one.
            var name = AssetReference.Parse(assets.GetRef(terrain.Heights)!).Path.Replace('#', '@');
            var next = new Shown(terrain.Material, name, field);
            used.Add(name);
            if (next == now) continue;
            // The old ground stays until the new one can be drawn.
            if (!Bake(assets, name, field))
            {
                if (now is not null) used.Add(now.Name);
                continue;
            }
            _shown[entity] = next;
            Place(world, assets, entity, next);
        }
        _refused = refused;
        if (solid) MakeSolid(world, solids);

        foreach (var entity in _shown.Keys.Except(stays).ToArray())
        {
            _shown.Remove(entity);
            foreach (var tile in Tiles(world, entity).Values) world.Despawn(tile);
        }
        foreach (var name in _baked.Keys.Except(used).ToArray()) Release(assets, name, 0);
    }

    private void MakeSolid(World world, Dictionary<Entity, HeightField> solids)
    {
        _hasColliders = solids.Count > 0;
        var gone = new List<Entity>();
        world.Query(new QuerySpec([QueryTerm.Read(PhysicsComponents.HeightField)])).ForEach((entity, row) =>
        {
            if (!solids.TryGetValue(entity, out var ground)) gone.Add(entity);
            else if (row.GetObject<HeightField>(PhysicsComponents.HeightField) == ground) solids.Remove(entity);
        });
        foreach (var entity in gone) world.Remove(entity, PhysicsComponents.HeightField);
        foreach (var (entity, ground) in solids) world.Insert(entity, PhysicsComponents.HeightField, ground);
    }

    internal static string? Refusal(float[] m)
    {
        const float Close = 1e-4f;
        var turned = MathF.Abs(m[1]) + MathF.Abs(m[2]) + MathF.Abs(m[4]) + MathF.Abs(m[6]) + MathF.Abs(m[8]) + MathF.Abs(m[9]);
        if (turned > Close) return "it is turned, and ground can only be moved";
        return MathF.Abs(m[0] - 1f) + MathF.Abs(m[5] - 1f) + MathF.Abs(m[10] - 1f) > Close ? "it is scaled, and ground can only be moved" : null;
    }

    private static int Across(TerrainField field) => field.Size / TerrainTiles.Size;

    private static string Reference(string name, int x, int z) => string.Create(CultureInfo.InvariantCulture, $"icicle.mesh:#terrain/{name}/{x},{z}");

    private static Dictionary<(int X, int Z), Entity> Tiles(World world, Entity terrain)
    {
        var tiles = new Dictionary<(int, int), Entity>();
        foreach (var (entity, tile, parent) in Query<TerrainTile, ChildOf>.In(world))
        {
            if (parent.Parent == terrain) tiles[(tile.X, tile.Z)] = entity;
        }
        return tiles;
    }

    /// <summary>Makes the meshes of a file anew where its heights are others; false while the renderer does not have them all.</summary>
    private bool Bake(AssetStore assets, string name, TerrainField field)
    {
        var across = Across(field);
        var (before, made) = _baked.GetValueOrDefault(name);
        _baked[name] = (field, Math.Max(made, across));
        var isReady = true;
        for (var z = 0; z < across; z++)
        for (var x = 0; x < across; x++)
        {
            var (left, near) = (x * TerrainTiles.Size - field.Size / 2, z * TerrainTiles.Size - field.Size / 2);
            // The slope at an edge looks one meter farther.
            var mesh = before is not null && field.SameIn(before, left - 1, near - 1, TerrainTiles.Size + 3, TerrainTiles.Size + 3)
                ? assets.Load(Reference(name, x, z))
                : assets.Create(Reference(name, x, z), TerrainTiles.Bake(field, left, near));
            isReady &= assets.GetState(mesh) == AssetState.Ready;
        }
        return isReady;
    }

    /// <summary>Lets go of the meshes of a file beyond so many along a side.</summary>
    private void Release(AssetStore assets, string name, int across)
    {
        var (field, made) = _baked[name];
        for (var z = 0; z < made; z++)
        for (var x = 0; x < made; x++)
        {
            if (x >= across || z >= across) assets.Release(Reference(name, x, z));
        }
        if (across == 0) _baked.Remove(name);
        else _baked[name] = (field, across);
    }

    private void Place(World world, AssetStore assets, Entity entity, Shown shown)
    {
        var (field, across) = (shown.Field, Across(shown.Field));
        if (_baked[shown.Name].Across > across) Release(assets, shown.Name, across);
        var old = Tiles(world, entity);
        for (var z = 0; z < across; z++)
        for (var x = 0; x < across; x++)
        {
            var (left, near) = (x * TerrainTiles.Size - field.Size / 2, z * TerrainTiles.Size - field.Size / 2);
            var renderer = new MeshRenderer { Mesh = assets.Load(Reference(shown.Name, x, z)), Material = shown.Material };
            var transform = new Transform(new Vector3(left, 0f, near));
            if (!old.Remove((x, z), out var tile)) world.Spawn(new Generated(), new ChildOf(entity), transform, renderer, new TerrainTile { X = x, Z = z });
            else
            {
                if (!world.Get<MeshRenderer>(tile).Equals(renderer)) world.Set(tile, renderer);
                if (!world.Get<Transform>(tile).Equals(transform)) world.Set(tile, transform);
            }
        }
        foreach (var tile in old.Values) world.Despawn(tile);
    }
}
