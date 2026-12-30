using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Gi;

namespace Icicle.Importers;

/// <summary>Takes the baked light of a Scene (<c>icicle.bakedLighting</c>) from its <c>.lighting</c> file as it is, once it is known to be whole.</summary>
public static class BakedLightingImporter
{
    public static ImporterDefinition Definition { get; } = new(
        id: "icicle.bakedLighting",
        version: 1,
        extensions: [AssetSuffixes.Lighting],
        produces: [RenderAssets.BakedLighting.Id],
        importAsync: ImportAsync);

    private static async Task<IReadOnlyDictionary<string, byte[]>> ImportAsync(ImportContext ctx)
    {
        var bytes = await ctx.ReadAsync(ctx.Path).ConfigureAwait(false);
        try
        {
            BakedLighting.Decode(bytes);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"\"{ctx.Path}\" is damaged: {ex.Message}. Bake the lighting again.", ex);
        }
        return new Dictionary<string, byte[]>(StringComparer.Ordinal) { [""] = bytes };
    }
}
