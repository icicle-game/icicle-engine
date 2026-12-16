using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Textures;

namespace Icicle.Importers;

internal static class ImporterSettings
{
    public static float PixelsPerUnit(ImportContext ctx)
    {
        var value = (float)ctx.Settings.RequiredNumber("pixelsPerUnit");
        if (!float.IsFinite(value) || value <= 0f)
            throw new InvalidOperationException($"Import Settings of \"{ctx.Path}\" are invalid: pixelsPerUnit must be positive.");
        return value;
    }

    public static (TextureUsage Usage, SamplerKind Sampler, (float X, float Y) Anchor) MainTexture(
        ImportContext ctx, int width, int height, TextureColorSpace colorSpace)
    {
        var settings = ctx.Settings;
        var linear = colorSpace == TextureColorSpace.Linear;
        var wrap = linear || (width == height && BitOperations.IsPow2(width));
        var usage = settings.String("usage") is { } u
            ? BakedTextureCodec.ParseUsage(u)
            : wrap ? TextureUsage.Wrap : TextureUsage.Atlas;
        if (linear && usage == TextureUsage.Atlas)
            throw new InvalidOperationException($"Import Settings of \"{ctx.Path}\" are invalid: usage \"atlas\" is not supported for linear textures; use \"wrap\".");
        var sampler = settings.String("sampler") is { } s
            ? SamplerKindExtensions.Parse(s)
            : usage == TextureUsage.Wrap ? SamplerKind.LinearRepeat : SamplerKind.LinearClamp;
        var anchor = settings.RequiredNumbers("anchor");
        return (usage, sampler, ((float)anchor[0], (float)anchor[1]));
    }

    public static JsonObject NumbersSchema(int count) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = count,
        ["maxItems"] = count,
    };

    public static (int Left, int Top, int Right, int Bottom)? NineSlice(ImportSettings settings) =>
        settings.Numbers("nineSlice") is { } n
            ? ((int)Math.Round(n[0]), (int)Math.Round(n[1]), (int)Math.Round(n[2]), (int)Math.Round(n[3]))
            : null;
}
