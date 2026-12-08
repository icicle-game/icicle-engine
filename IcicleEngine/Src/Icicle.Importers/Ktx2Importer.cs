using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Importers;

/// <summary>
/// Pure managed KTX2 v2.0 importer (<c>icicle.ktx2</c> v1) producing <see cref="BakedTexture"/>
/// assets with a zero-transcode fast path for complete SizeTier mip chains.
/// </summary>
public static class Ktx2Importer
{
    public const string Id = "icicle.ktx2";
    public const int Version = 1;

    private static JsonObject NumbersSchema(int count) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = count,
        ["maxItems"] = count,
    };

    private static JsonObject BuildSettingsSchema()
    {
        var samplers = new JsonArray();
        foreach (var kind in SamplerKindExtensions.All)
            samplers.Add((JsonNode?)JsonValue.Create(kind.ToWireName()));

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["usage"] = new JsonObject { ["enum"] = new JsonArray("wrap", "atlas") },
                ["sampler"] = new JsonObject { ["enum"] = samplers },
                ["pixelsPerUnit"] = new JsonObject { ["type"] = "number" },
                ["anchor"] = NumbersSchema(2),
                ["nineSlice"] = NumbersSchema(4),
            },
            ["required"] = new JsonArray("pixelsPerUnit", "anchor"),
            ["additionalProperties"] = false,
        };
    }

    private static JsonObject BuildDefaults() => new()
    {
        ["pixelsPerUnit"] = 100.0,
        ["anchor"] = new JsonArray(0.5, 0.5),
    };

    public static ImporterDefinition Definition { get; } = new(
        id: Id,
        version: Version,
        extensions: [".ktx2"],
        produces: ["icicle.texture"],
        importAsync: ImportAsync,
        settingsSchema: BuildSettingsSchema(),
        defaults: BuildDefaults());

    private static bool IsWrapTierSize(int size) => size is 256 or 512 or 1024 or 2048;

    private static async Task<IReadOnlyDictionary<string, byte[]>> ImportAsync(ImportContext ctx)
    {
        JsonObject s = ctx.Settings;
        InvalidOperationException Invalid(string why) =>
            new($"Import Settings of \"{ctx.Path}\" are invalid: {why}.");

        float pixelsPerUnit = (float)ReadNumber(s["pixelsPerUnit"]);
        if (!float.IsFinite(pixelsPerUnit) || pixelsPerUnit <= 0f)
            throw Invalid("pixelsPerUnit must be positive");

        byte[] sourceBytes = await ctx.ReadAsync(ctx.Path).ConfigureAwait(false);
        Ktx2Texture ktx;
        try
        {
            ktx = Ktx2Codec.Decode(sourceBytes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"\"{ctx.Path}\" cannot be decoded as KTX2: {ex.Message}", ex);
        }

        TextureColorSpace colorSpace = ktx.Format.IsSrgb() ? TextureColorSpace.Srgb : TextureColorSpace.Linear;
        bool isSquarePow2 = ktx.Width == ktx.Height && ktx.Width > 0 && BitOperations.IsPow2((uint)ktx.Width);
        TextureUsage usage = s["usage"] is not null
            ? BakedTextureCodec.ParseUsage(ReadString(s["usage"]))
            : (colorSpace == TextureColorSpace.Linear || isSquarePow2 ? TextureUsage.Wrap : TextureUsage.Atlas);
        if (colorSpace == TextureColorSpace.Linear && usage == TextureUsage.Atlas)
            throw Invalid("usage \"atlas\" is not supported for linear KTX2 textures; use \"wrap\"");
        SamplerKind sampler = s["sampler"] is not null
            ? SamplerKindExtensions.Parse(ReadString(s["sampler"]))
            : (usage == TextureUsage.Wrap ? SamplerKind.LinearRepeat : SamplerKind.LinearClamp);

        var anchorArr = s["anchor"]!.AsArray();
        var anchor = ((float)ReadNumber(anchorArr[0]), (float)ReadNumber(anchorArr[1]));
        (int, int, int, int)? nineSlice = ReadNineSlice(s["nineSlice"]);

        int outWidth;
        int outHeight;
        IReadOnlyList<byte[]> outLevels;
        GpuTextureFormat outFormat;

        if (usage == TextureUsage.Wrap)
        {
            int fullMips = BitOperations.Log2((uint)ktx.Width) + 1;
            if (ktx.Width == ktx.Height && IsWrapTierSize(ktx.Width) && ktx.Levels.Count == fullMips)
            {
                // Fast path: square wrap SizeTier with complete mip chain passes compressed bytes zero-transcode.
                outWidth = ktx.Width;
                outHeight = ktx.Height;
                outLevels = ktx.Levels;
                outFormat = ktx.Format;
            }
            else
            {
                byte[] rgba0 = ktx.Format.IsCompressed()
                    ? BlockTextureCodec.Decode(ktx.Levels[0], ktx.Width, ktx.Height, ktx.Format)
                    : ktx.Levels[0];
                int tier = MipmapGenerator.ChooseSizeTier(ktx.Width, ktx.Height);
                bool nearest = sampler is SamplerKind.NearestRepeat or SamplerKind.NearestClamp;
                byte[][] rgbaLevels = MipmapGenerator.GenerateMipChain(
                    rgba0, ktx.Width, ktx.Height, tier, nearest, srgb: colorSpace == TextureColorSpace.Srgb);

                outWidth = tier;
                outHeight = tier;
                if (ktx.Format.IsCompressed() && BlockTextureCodec.CanEncode(ktx.Format))
                {
                    var encodedLevels = new byte[rgbaLevels.Length][];
                    for (int i = 0; i < rgbaLevels.Length; i++)
                    {
                        int mw = Math.Max(1, tier >> i);
                        encodedLevels[i] = BlockTextureCodec.Encode(rgbaLevels[i], mw, mw, ktx.Format);
                    }
                    outLevels = encodedLevels;
                    outFormat = ktx.Format;
                }
                else
                {
                    outLevels = rgbaLevels;
                    outFormat = colorSpace == TextureColorSpace.Srgb ? GpuTextureFormat.Rgba8UnormSrgb : GpuTextureFormat.Rgba8Unorm;
                }
            }
        }
        else
        {
            outWidth = ktx.Width;
            outHeight = ktx.Height;
            outLevels = [ktx.Levels[0]];
            outFormat = ktx.Format;
        }

        byte[] baked = BakedTextureCodec.Encode(new BakedTexture
        {
            ColorSpace = colorSpace,
            Usage = usage,
            Sampler = sampler,
            SourceSize = (ktx.Width, ktx.Height),
            PixelsPerUnit = pixelsPerUnit,
            Anchor = anchor,
            NineSlice = nineSlice,
            Width = outWidth,
            Height = outHeight,
            Levels = outLevels,
            Format = outFormat,
        });

        return new Dictionary<string, byte[]>(StringComparer.Ordinal) { [""] = baked };
    }

    private static string ReadString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out string? s) ? s : string.Empty;

    private static double ReadNumber(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out double d)) return d;
            if (v.TryGetValue<long>(out long l)) return l;
            if (v.TryGetValue<int>(out int i)) return i;
        }
        return double.NaN;
    }

    private static (int Left, int Top, int Right, int Bottom)? ReadNineSlice(JsonNode? node)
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
