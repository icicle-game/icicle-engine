using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Textures;

namespace Icicle.Importers;

internal static class ImporterSettings
{
    public static float PixelsPerUnit(ImportContext ctx)
    {
        var value = ctx.Settings.Float("pixelsPerUnit");
        return value > 0f ? value : throw ctx.Settings.Invalid("pixelsPerUnit", "must be positive");
    }

    public static (TextureUsage Usage, SamplerKind Sampler, (float X, float Y) Anchor) MainTexture(
        ImportContext ctx, int width, int height, TextureColorSpace colorSpace)
    {
        var settings = ctx.Settings;
        var linear = colorSpace == TextureColorSpace.Linear;
        var wrap = linear || (width == height && BitOperations.IsPow2(width));
        var usage = settings.StringOrNull("usage") is { } u
            ? BakedTextureCodec.ParseUsage(u)
            : wrap ? TextureUsage.Wrap : TextureUsage.Atlas;
        if (linear && usage == TextureUsage.Atlas)
            throw new InvalidOperationException($"Import Settings of \"{ctx.Path}\" are invalid: usage \"atlas\" is not supported for linear textures; use \"wrap\".");
        var sampler = settings.StringOrNull("sampler") is { } s
            ? SamplerKindExtensions.Parse(s)
            : usage == TextureUsage.Wrap ? SamplerKind.LinearRepeat : SamplerKind.LinearClamp;
        var anchor = settings.Floats("anchor", 2);
        return (usage, sampler, (anchor[0], anchor[1]));
    }

    /// <summary>Takes the large levels of a Texture that is stored in tiles; null when the setting <c>streaming</c> is off, for code that reads all levels from the Asset itself.</summary>
    public static Action<string, byte[]>? TilesOf(ImportContext ctx) => ctx.Settings.BoolOrNull("streaming") ?? true ? ctx.EmitChunk : null;

    public static JsonObject NumbersSchema(int count) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = count,
        ["maxItems"] = count,
    };

    public static (int Left, int Top, int Right, int Bottom)? NineSlice(JsonFields settings) =>
        settings.NumbersOrNull("nineSlice") is { } n
            ? ((int)Math.Round(n[0]), (int)Math.Round(n[1]), (int)Math.Round(n[2]), (int)Math.Round(n[3]))
            : null;
}
