using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Gi;

namespace Icicle.Importers;

/// <summary>
/// Pure managed HDRI equirectangular importer (<c>icicle.envMap</c> v1) supporting Radiance <c>.hdr</c>
/// and OpenEXR <c>.exr</c> inputs, prefiltering octahedral 256x256 RGBM GGX mips + SH9 + hemisphere ambient.
/// </summary>
public static class EnvMapImporter
{
    public const string Id = "icicle.envMap";
    public const int Version = 1;

    private static JsonObject BuildSettingsSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["exposure"] = new JsonObject { ["type"] = "number", ["minimum"] = -16, ["maximum"] = 16 },
            ["maxLuminance"] = new JsonObject { ["type"] = "number", ["minimum"] = 1, ["maximum"] = 32 },
        },
        ["additionalProperties"] = false,
    };

    private static JsonObject BuildDefaults() => new()
    {
        ["exposure"] = 0.0,
        ["maxLuminance"] = (double)EnvMapCache.RgbMMaxRange,
    };

    public static ImporterDefinition Definition { get; } = new(
        id: Id,
        version: Version,
        extensions: [".hdr", ".exr"],
        produces: ["icicle.envMap"],
        importAsync: ImportAsync,
        settingsSchema: BuildSettingsSchema(),
        defaults: BuildDefaults(),
        look: new AssetLook("Environment", "texture", "texture"));

    /// <summary>Decodes Radiance <c>.hdr</c> or OpenEXR <c>.exr</c> bytes detected by container signature.</summary>
    public static DecodedHdrImage DecodeHdr(string name, ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (HdrCodec.IsHdr(bytes))
                return HdrCodec.Decode(bytes);
            if (ExrCodec.IsExr(bytes))
                return ExrCodec.Decode(bytes);
            throw new InvalidDataException("unsupported HDR environment format; expected Radiance HDR (.hdr) or OpenEXR (.exr)");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"\"{name}\" cannot be decoded: {ex.Message}", ex);
        }
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> ImportAsync(ImportContext ctx)
    {
        var s = ctx.Settings;
        var exposure = s["exposure"] is JsonValue ev && ev.TryGetValue<double>(out var ed) && double.IsFinite(ed)
            ? (float)Math.Clamp(ed, -16.0, 16.0)
            : 0f;
        var maxLum = s["maxLuminance"] is JsonValue mv && mv.TryGetValue<double>(out var md) && double.IsFinite(md) && md > 0
            ? (float)Math.Clamp(md, 1.0, EnvMapCache.RgbMMaxRange)
            : EnvMapCache.RgbMMaxRange;

        var sourceBytes = await ctx.ReadAsync(ctx.Path).ConfigureAwait(false);
        var hdr = DecodeHdr(ctx.Path, sourceBytes);

        var rgb = hdr.Rgb;
        if (MathF.Abs(exposure) > 1e-5f)
        {
            var scale = MathF.Pow(2f, exposure);
            rgb = new float[hdr.Rgb.Length];
            for (var i = 0; i < hdr.Rgb.Length; i++)
                rgb[i] = hdr.Rgb[i] * scale;
        }

        var baked = EnvMapCache.BakeEquirectangularEnvMap(rgb, hdr.Width, hdr.Height, maxLum);
        return new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [""] = BakedEnvMapCodec.Encode(baked),
        };
    }
}
