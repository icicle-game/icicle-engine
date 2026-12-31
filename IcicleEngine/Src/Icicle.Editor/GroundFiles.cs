using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;

namespace Icicle.Editor;

/// <summary>The files of the ground and of its plants, which the Inspector and the brush of the Viewport change together.</summary>
public sealed class GroundFiles(AppSession main, Action<EditorToast> toast, Action rebuild)
{
    // The App is sent the squares that a stroke went over, not all of them, unless the first makes room on a ground that has grown.
    public AssetDocuments<TerrainField> Terrains { get; } = new(new(main, TerrainField.Kind.Id, AssetSuffixes.Terrain,
        static (_, json) => Task.FromResult(TerrainField.Parse(json ?? throw new FormatException("Missing terrain."))),
        Paths.BaseName, static field => field.ToJson(), toast, rebuild, Changes: static (before, now) => now.Size == before.Size ? now.ChangesFrom(before) : null));

    public AssetDocuments<PlantField> Plants { get; } = new(new(main, PlantField.Kind.Id, AssetSuffixes.Plants,
        static (_, json) => Task.FromResult(PlantField.Parse(json ?? throw new FormatException("Missing plants."))),
        Paths.BaseName, static field => field.ToJson(), toast, rebuild, Changes: static (before, now) => now.Size == before.Size ? now.ChangesFrom(before) : null));

    /// <summary>A new kind of plants of a shape, as many and as large as looks right for it.</summary>
    public static PlantKind KindOf(PlantShape shape, string name) => shape switch
    {
        PlantShape.Grass => new() { Name = name, PerSquareMeter = 14f },
        PlantShape.Flower => new() { Name = name, Shape = shape, PerSquareMeter = 3f, Range = 45f },
        PlantShape.Bush => new() { Name = name, Shape = shape, PerSquareMeter = 0.15f, MinSize = 0.7f, MaxSize = 1.4f, Align = 0f, Range = 150f, CastsShadow = true },
        PlantShape.Tree => new() { Name = name, Shape = shape, PerSquareMeter = 0.02f, MaxSize = 1.4f, Align = 0f, CastsShadow = true, Trunk = new(0.2f, 3f) },
        _ => new() { Name = name, Shape = shape, PerSquareMeter = 0.5f, Align = 0f, Range = 100f, CastsShadow = true },
    };

    /// <summary>
    /// Makes level ground in a folder: its heights, a Material that looks like short grass, and kinds of plants of which none grows yet.
    /// Answers the Components that show them.
    /// </summary>
    public static async Task<JsonObject> CreateAsync(AssetCatalogue assets, string folder, Func<PlantShape, string> nameOf)
    {
        string At(string ending) => folder.Length == 0 ? "Terrain" + ending : $"{folder}/Terrain{ending}";
        var picture = await assets.CreateAsync(At(".png"), bytes: GroundTexture.Png());
        var material = await assets.CreateAsync(At(AssetSuffixes.Material), new JsonObject
        {
            ["shadingModel"] = "icicle.pbr@2",
            ["params"] = new JsonObject
            {
                ["baseColorTexture"] = assets.RefOf("icicle.texture", picture),
                ["metallicFactor"] = 0.0,
                ["roughnessFactor"] = 0.95,
                ["specularFactor"] = 0.25,
                // A picture for 4 meters.
                ["uvScale"] = new JsonArray(0.25, 0.25),
            },
        });
        const int Size = 256;
        var heights = await assets.CreateAsync(At(AssetSuffixes.Terrain), new TerrainField(Size).ToJson());
        var kinds = new[] { PlantShape.Grass, PlantShape.Flower, PlantShape.Bush, PlantShape.Tree }.Select(shape => KindOf(shape, nameOf(shape)));
        var plants = await assets.CreateAsync(At(AssetSuffixes.Plants), new PlantField(Size, [.. kinds]).ToJson());
        return new JsonObject
        {
            ["icicle.Terrain"] = new JsonObject { ["heights"] = assets.RefOf(TerrainField.Kind.Id, heights), ["material"] = assets.RefOf("icicle.material", material) },
            ["icicle.Plants"] = new JsonObject { ["paint"] = assets.RefOf(PlantField.Kind.Id, plants) },
            ["icicle.RigidBody"] = new JsonObject { ["kind"] = "static" },
            ["icicle.Collider"] = new JsonObject { ["shape"] = "heightField", ["friction"] = 0.6 },
        };
    }

    public void Changed(IReadOnlyList<string> paths)
    {
        Terrains.Changed(paths);
        Plants.Changed(paths);
    }
}
