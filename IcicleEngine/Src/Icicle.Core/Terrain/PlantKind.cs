using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>What a plant looks like: one of those that come with the engine, or a mesh of one's own.</summary>
public enum PlantShape
{
    Grass,
    Flower,
    Bush,
    Tree,
    Mesh,
}

/// <summary>The part of a plant that one bumps into: a post of <paramref name="Radius"/> and <paramref name="Height"/> meters, for a plant of size 1.</summary>
public sealed record TrunkShape(float Radius, float Height);

/// <summary>A kind of plant that is painted on the ground: how it looks, and where it may stand.</summary>
public sealed record PlantKind
{
    /// <summary>What the paint of the kind goes by in the file. Which places plants take depends on it too, so two kinds do not stand in each other.</summary>
    public string Name { get; init; } = "";
    public PlantShape Shape { get; init; }
    /// <summary>A reference to the mesh of <see cref="PlantShape.Mesh"/>.</summary>
    public string Mesh { get; init; } = "";
    /// <summary>A reference to a Material; empty for the one the plant or the mesh brings.</summary>
    public string Material { get; init; } = "";
    /// <summary>How many there are where all is painted.</summary>
    public float PerSquareMeter { get; init; } = 8f;
    public float MinSize { get; init; } = 0.8f;
    public float MaxSize { get; init; } = 1.2f;
    /// <summary>The steepest ground it stands on, in radians.</summary>
    public float MaxSlope { get; init; } = 40f * MathF.PI / 180f;
    /// <summary>The lowest and the highest ground it stands on, in meters.</summary>
    public float MinHeight { get; init; } = -TerrainField.MaxHeight;
    public float MaxHeight { get; init; } = TerrainField.MaxHeight;
    /// <summary>From 0 for upright to 1 for square to the ground.</summary>
    public float Align { get; init; } = 0.5f;
    /// <summary>From how many meters on none is seen any more; they vanish one after the other on the way.</summary>
    public float Range { get; init; } = 60f;
    public bool CastsShadow { get; init; }
    /// <summary>With one, plants are solid and there everywhere, not only around the camera.</summary>
    public TrunkShape? Trunk { get; init; }

    private static readonly PlantKind Usual = new();
    private static readonly string[] Shapes = ["grass", "flower", "bush", "tree", "mesh"];

    /// <summary>The numbers of a kind: their names in the file, and what they may be.</summary>
    private static readonly (string Name, Func<PlantKind, float> Get, Func<PlantKind, float, PlantKind> With, float Min, float Max)[] Numbers =
    [
        ("perSquareMeter", static k => k.PerSquareMeter, static (k, v) => k with { PerSquareMeter = v }, 0.0001f, 100f),
        ("minSize", static k => k.MinSize, static (k, v) => k with { MinSize = v }, 0.01f, 100f),
        ("maxSize", static k => k.MaxSize, static (k, v) => k with { MaxSize = v }, 0.01f, 100f),
        ("maxSlope", static k => k.MaxSlope, static (k, v) => k with { MaxSlope = v }, 0f, 1.5708f),
        ("minHeight", static k => k.MinHeight, static (k, v) => k with { MinHeight = v }, -TerrainField.MaxHeight, TerrainField.MaxHeight),
        ("maxHeight", static k => k.MaxHeight, static (k, v) => k with { MaxHeight = v }, -TerrainField.MaxHeight, TerrainField.MaxHeight),
        ("align", static k => k.Align, static (k, v) => k with { Align = v }, 0f, 1f),
        ("range", static k => k.Range, static (k, v) => k with { Range = v }, 1f, 2000f),
    ];

    /// <summary>As it is in a file, without what is as usual.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["name"] = Name };
        if (Shape != Usual.Shape) json["shape"] = Shapes[(int)Shape];
        if (Mesh.Length > 0) json["mesh"] = Mesh;
        if (Material.Length > 0) json["material"] = Material;
        foreach (var (name, get, _, _, _) in Numbers)
        {
            if (get(this) != get(Usual)) json[name] = ValueCodec.ShortestF32(get(this));
        }
        if (CastsShadow) json["shadow"] = true;
        if (Trunk is { } trunk) json["trunk"] = new JsonObject { ["radius"] = ValueCodec.ShortestF32(trunk.Radius), ["height"] = ValueCodec.ShortestF32(trunk.Height) };
        return json;
    }

    /// <summary>Reads what <see cref="ToJson"/> writes; <paramref name="path"/> is what an error calls it.</summary>
    public static PlantKind Parse(JsonNode? node, string path)
    {
        static Exception Wrong(string at, string why) => new FormatException($"{at} {why}.");
        var fields = new JsonFields(node as JsonObject ?? throw Wrong(path, "must be a table"), path: path, error: Wrong);
        var kind = new PlantKind
        {
            Name = fields.String("name"),
            Mesh = fields.StringOrNull("mesh") ?? "",
            Material = fields.StringOrNull("material") ?? "",
            CastsShadow = fields.BoolOrNull("shadow") ?? false,
        };
        if (kind.Name.Length == 0) throw fields.Invalid("name", "must not be empty");
        if (fields.StringOrNull("shape") is { } shape)
            kind = kind with { Shape = Array.IndexOf(Shapes, shape) is >= 0 and var at ? (PlantShape)at : throw fields.Invalid("shape", $"must be one of {string.Join(", ", Shapes)}") };
        foreach (var (name, _, with, min, max) in Numbers)
        {
            if (fields.FloatOrNull(name) is { } value) kind = with(kind, value >= min && value <= max ? value : throw fields.Invalid(name, $"must be from {min} to {max}"));
        }
        if (kind.MinSize > kind.MaxSize) throw fields.Invalid("minSize", "must not be more than maxSize");
        if (fields.Json("trunk") is { } post)
        {
            var trunk = new JsonFields(post as JsonObject ?? throw fields.Invalid("trunk", "must be a table"), path: $"{path}.trunk", error: Wrong);
            kind = kind with { Trunk = new(trunk.Float("radius"), trunk.Float("height")) };
            if (!(kind.Trunk.Radius > 0f && kind.Trunk.Height > 0f)) throw fields.Invalid("trunk", "must be thicker and higher than 0");
        }
        foreach (var name in fields.Names)
        {
            if (name is not ("name" or "shape" or "mesh" or "material" or "shadow" or "trunk") && !Array.Exists(Numbers, number => number.Name == name))
                throw fields.Invalid(name, "is no field of a kind of plants");
        }
        return kind;
    }
}
