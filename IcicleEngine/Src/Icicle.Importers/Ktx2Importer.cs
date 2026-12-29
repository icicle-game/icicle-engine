using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Importers;

/// <summary>
/// Pure managed KTX2 v2.0 importer (<c>icicle.ktx2</c>) producing <see cref="BakedTexture"/>
/// assets with a zero-transcode fast path for complete mip chains whose sides are powers of two.
/// </summary>
public static class Ktx2Importer
{
    public const string Id = "icicle.ktx2";
    public const int Version = 4;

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
                ["streaming"] = new JsonObject { ["type"] = "boolean" },
                ["pixelsPerUnit"] = new JsonObject { ["type"] = "number" },
                ["anchor"] = ImporterSettings.NumbersSchema(2),
                ["nineSlice"] = ImporterSettings.NumbersSchema(4),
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

    private static async Task<IReadOnlyDictionary<string, byte[]>> ImportAsync(ImportContext ctx)
    {
        float pixelsPerUnit = ImporterSettings.PixelsPerUnit(ctx);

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
        var (usage, sampler, anchor) = ImporterSettings.MainTexture(ctx, ktx.Width, ktx.Height, colorSpace);
        (int, int, int, int)? nineSlice = ImporterSettings.NineSlice(ctx.Settings);

        int outWidth;
        int outHeight;
        IReadOnlyList<byte[]> outLevels;
        GpuTextureFormat outFormat;

        if (usage == TextureUsage.Wrap)
        {
            int fullMips = BitOperations.Log2((uint)Math.Max(ktx.Width, ktx.Height)) + 1;
            if (MipmapGenerator.ChooseSize(ktx.Width, ktx.Height) == (ktx.Width, ktx.Height) && ktx.Levels.Count == fullMips)
            {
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
                (outWidth, outHeight) = MipmapGenerator.ChooseSize(ktx.Width, ktx.Height);
                bool nearest = sampler is SamplerKind.NearestRepeat or SamplerKind.NearestClamp;
                byte[][] rgbaLevels = MipmapGenerator.GenerateMipChain(
                    rgba0, ktx.Width, ktx.Height, outWidth, outHeight, nearest, srgb: colorSpace == TextureColorSpace.Srgb);

                if (ktx.Format.IsCompressed() && BlockTextureCodec.CanEncode(ktx.Format))
                {
                    var encodedLevels = new byte[rgbaLevels.Length][];
                    for (int i = 0; i < rgbaLevels.Length; i++)
                    {
                        encodedLevels[i] = BlockTextureCodec.Encode(rgbaLevels[i], Math.Max(1, outWidth >> i), Math.Max(1, outHeight >> i), ktx.Format);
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

        var texture = new BakedTexture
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
        };

        return new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [""] = BakedTextureCodec.Encode(ImporterSettings.TilesOf(ctx) is { } emit ? TextureTile.Split(texture, "texture", emit) : texture),
        };
    }
}
