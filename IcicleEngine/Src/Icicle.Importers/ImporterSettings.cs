using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Textures;

namespace Icicle.Importers;

internal static class ImporterSettings
{
    public static float PixelsPerUnit(ImportContext ctx)
    {
        var value = (float)ReadNumber(ctx.Settings["pixelsPerUnit"]);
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
        var usage = settings["usage"] is { } u
            ? BakedTextureCodec.ParseUsage(ReadString(u))
            : wrap ? TextureUsage.Wrap : TextureUsage.Atlas;
        if (linear && usage == TextureUsage.Atlas)
            throw new InvalidOperationException($"Import Settings of \"{ctx.Path}\" are invalid: usage \"atlas\" is not supported for linear textures; use \"wrap\".");
        var sampler = settings["sampler"] is { } s
            ? SamplerKindExtensions.Parse(ReadString(s))
            : usage == TextureUsage.Wrap ? SamplerKind.LinearRepeat : SamplerKind.LinearClamp;
        var anchor = settings["anchor"]!.AsArray();
        return (usage, sampler, ((float)ReadNumber(anchor[0]), (float)ReadNumber(anchor[1])));
    }

    public static JsonObject NumbersSchema(int count) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = count,
        ["maxItems"] = count,
    };

    public static string ReadString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out string? s) ? s : string.Empty;

    public static double ReadNumber(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out double d)) return d;
            if (v.TryGetValue<long>(out long l)) return l;
            if (v.TryGetValue<int>(out int i)) return i;
        }
        return double.NaN;
    }

    public static (int Left, int Top, int Right, int Bottom)? ReadNineSlice(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count != 4)
            return null;
        return (
            (int)Math.Round(ReadNumber(arr[0])),
            (int)Math.Round(ReadNumber(arr[1])),
            (int)Math.Round(ReadNumber(arr[2])),
            (int)Math.Round(ReadNumber(arr[3])));
    }
}
