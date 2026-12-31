using System.Numerics;
using Icicle.Core;
using Icicle.Render;

namespace Icicle.Nature;

/// <summary>Lets grass, flowers, bushes and trees grow on the <see cref="Terrain"/> of the same Entity, where the brush of the Viewport paints them.</summary>
[IcicleComponent("icicle.Plants", Track = true, Requires = [typeof(Terrain)])]
public partial struct Plants
{
    /// <summary>The kinds of plants and where they grow.</summary>
    [IcicleField(AssetKind = "icicle.plants")]
    public AssetHandle Paint;
}

/// <summary>A tree or another plant with a trunk that a <see cref="Plants"/> has made. It stands in the world, not under its ground, since only such Entities are solid.</summary>
[IcicleComponent("icicle.PlantTrunk", Derived = true)]
public partial struct PlantTrunk
{
    /// <summary>The Entity with the <see cref="Plants"/>.</summary>
    public Entity Of;

    /// <summary>The number of its kind.</summary>
    public int Kind;

    /// <summary>The number of its square of 32 meters along X, from the middle.</summary>
    public int X;

    /// <summary>The number of its square of 32 meters along Z, from the middle.</summary>
    public int Z;
}

/// <summary>The wind in the whole World, which moves plants and whatever has a Material with Wind Sway. It pushes no bodies. Of several the first counts; without one the air stands still.</summary>
[IcicleComponent("icicle.Wind", Track = true)]
public partial struct Wind
{
    /// <summary>Where it blows, as an Entity that is turned that far around Y looks: 0 is along -Z.</summary>
    [IcicleField(Unit = "rad")]
    public float Heading = 0.8f;

    /// <summary>How fast it blows. At 3 grass moves a little, at 12 and more it lies down as far as its Material lets it.</summary>
    [IcicleField(Min = 0, Unit = "m/s")]
    public float Speed = 4f;

    /// <summary>How much it comes in gusts that run over the field: 0 blows evenly.</summary>
    [IcicleField(Min = 0, Max = 1, Slider = [0, 1])]
    public float Gusts = 0.6f;
}

/// <summary>Pushes the plants around its Entity aside, such as grass around the feet of who walks through it. Of all in a World the 16 nearest to the camera do.</summary>
[IcicleComponent("icicle.PlantPusher", Track = true)]
public partial struct PlantPusher
{
    /// <summary>How far around the Entity.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float Radius = 0.7f;
}

/// <summary>A <see cref="Plants"/> on a ground that is there.</summary>
internal readonly record struct PlantedGround(Entity Entity, PlantField Plants, TerrainField Ground, Vector3 At, bool IsShown)
{
    /// <summary>Those whose files are loaded, on ground that is not left out.</summary>
    public static List<PlantedGround> Collect(World world)
    {
        var found = new List<PlantedGround>();
        var assets = world.Resource<AssetStore>();
        var hidden = world.FindObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        foreach (var (entity, plants, terrain, visibility) in Query<Plants, Terrain, InheritedVisibility>.In(world))
        {
            if (assets.GetData<PlantField>(plants.Paint) is not { } field || assets.GetData<TerrainField>(terrain.Heights) is not { } ground) continue;
            var matrix = TransformMath.CurrentGlobalMatrix(world, entity);
            if (TerrainGround.Refusal(matrix) is not null) continue;
            found.Add(new(entity, field, ground, new(matrix[3], matrix[7], matrix[11]), VisibilityComponents.Drawn(visibility.State, hidden, entity)));
        }
        return found;
    }

    /// <summary>Whether a kind stands the same in both, in a square and as far around it as a plant looks.</summary>
    public bool StandsAsIn(in PlantedGround other, int kind, int left, int near, int meters)
    {
        // A plant may stand a cell outside the square that its cell begins in.
        var more = (int)MathF.Ceiling(1f / MathF.Sqrt(Plants.Kinds[kind].PerSquareMeter)) + 2;
        return Plants.SameIn(other.Plants, kind, left - 1, near - 1, meters + more, meters + more) && Ground.SameIn(other.Ground, left - 2, near - 2, meters + more + 2, meters + more + 2);
    }
}
