using System.Text;
using Icicle.Core;
using Icicle.Render.Features;

namespace Icicle.Importers;

/// <summary>Reads 3D color LUTs from <c>.cube</c> files (<c>icicle.colorLut</c>).</summary>
public static class CubeLutImporter
{
    public static ImporterDefinition Definition { get; } = new(
        id: "icicle.cube",
        version: 1,
        extensions: [".cube"],
        produces: ["icicle.colorLut"],
        importAsync: ImportAsync,
        look: new AssetLook("Color LUT", "texture", "texture"));

    private static async Task<IReadOnlyDictionary<string, byte[]>> ImportAsync(ImportContext ctx)
    {
        var text = Encoding.UTF8.GetString(await ctx.ReadAsync(ctx.Path).ConfigureAwait(false));
        try
        {
            return new Dictionary<string, byte[]>(StringComparer.Ordinal) { [""] = ColorLut.ParseCube(text).Encode() };
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"\"{ctx.Path}\" cannot be read as a color LUT. {ex.Message}", ex);
        }
    }
}
