using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Importers;

/// <summary>
/// Pure managed PNG/JPEG importer (<c>icicle.image</c> v5) producing <see cref="BakedTexture"/>
/// assets with SizeTier wrap mip chains, optional GPU block compression, atlas textures, and optional sprite-sheet slices.
/// </summary>
public static class ImageImporter
{
    public const string Id = "icicle.image";
    public const int Version = 5;

    private static readonly char[] ForbiddenSliceNameChars = ['#', ':', '\\'];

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
                ["colorSpace"] = new JsonObject { ["enum"] = new JsonArray("srgb", "linear") },
                ["usage"] = new JsonObject { ["enum"] = new JsonArray("wrap", "atlas") },
                ["sampler"] = new JsonObject { ["enum"] = samplers },
                ["compression"] = new JsonObject { ["enum"] = new JsonArray("none", "bc7", "bc3", "bc1", "astc4x4") },
                ["pixelsPerUnit"] = new JsonObject { ["type"] = "number" },
                ["anchor"] = NumbersSchema(2),
                ["nineSlice"] = NumbersSchema(4),
                ["slices"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["name"] = new JsonObject { ["type"] = "string" },
                            ["rect"] = NumbersSchema(4),
                            ["anchor"] = NumbersSchema(2),
                            ["nineSlice"] = NumbersSchema(4),
                        },
                        ["required"] = new JsonArray("name", "rect"),
                        ["additionalProperties"] = false,
                    },
                },
            },
            ["required"] = new JsonArray("colorSpace", "pixelsPerUnit", "anchor"),
            ["additionalProperties"] = false,
        };
    }

    private static JsonObject BuildDefaults() => new()
    {
        ["colorSpace"] = "srgb",
        ["pixelsPerUnit"] = 100.0,
        ["anchor"] = new JsonArray(0.5, 0.5),
    };

    public static ImporterDefinition Definition { get; } = new(
        id: Id,
        version: Version,
        extensions: [".png", ".jpg", ".jpeg"],
        produces: ["icicle.texture"],
        importAsync: ImportAsync,
        settingsSchema: BuildSettingsSchema(),
        defaults: BuildDefaults());

    /// <summary>Decodes PNG or JPEG bytes detected by container signature.</summary>
    public static DecodedImage DecodeImage(string name, ReadOnlySpan<byte> bytes)
    {
        try
        {
            if (PngCodec.IsPng(bytes))
                return PngCodec.Decode(bytes);
            if (JpegCodec.IsJpeg(bytes))
                return JpegCodec.Decode(bytes);
            throw new InvalidDataException("unsupported image format; expected PNG or JPEG");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"\"{name}\" cannot be decoded: {ex.Message}", ex);
        }
    }

    /// <summary>Encodes a decoded RGBA8 image into a <see cref="BakedTexture"/> byte payload.</summary>
    public static byte[] BakeTexture(
        DecodedImage image,
        TextureColorSpace colorSpace,
        TextureUsage usage,
        SamplerKind sampler,
        float pixelsPerUnit = 100f,
        (float X, float Y)? anchor = null,
        (int Left, int Top, int Right, int Bottom)? nineSlice = null,
        GpuTextureFormat format = GpuTextureFormat.Undefined)
    {
        byte[][] levels;
        int width;
        int height;
        if (usage == TextureUsage.Wrap)
        {
            int tier = MipmapGenerator.ChooseSizeTier(image.Width, image.Height);
            bool nearest = sampler is SamplerKind.NearestRepeat or SamplerKind.NearestClamp;
            levels = MipmapGenerator.GenerateMipChain(
                image.Pixels,
                image.Width,
                image.Height,
                tier,
                nearest: nearest,
                srgb: colorSpace == TextureColorSpace.Srgb);
            width = tier;
            height = tier;
        }
        else
        {
            levels = [image.Pixels];
            width = image.Width;
            height = image.Height;
        }

        if (format != GpuTextureFormat.Undefined && format.IsCompressed())
        {
            var encoded = new byte[levels.Length][];
            for (int i = 0; i < levels.Length; i++)
            {
                int mw = Math.Max(1, width >> i);
                int mh = Math.Max(1, height >> i);
                encoded[i] = BlockTextureCodec.Encode(levels[i], mw, mh, format);
            }
            levels = encoded;
        }

        return BakedTextureCodec.Encode(new BakedTexture
        {
            ColorSpace = colorSpace,
            Usage = usage,
            Sampler = sampler,
            SourceSize = (image.Width, image.Height),
            PixelsPerUnit = pixelsPerUnit,
            Anchor = anchor ?? (0.5f, 0.5f),
            NineSlice = nineSlice,
            Width = width,
            Height = height,
            Levels = levels,
            Format = format,
        });
    }

    private static GpuTextureFormat ResolveCompressionFormat(string? compression, TextureColorSpace colorSpace)
    {
        bool srgb = colorSpace == TextureColorSpace.Srgb;
        return compression switch
        {
            null or "" or "none" => GpuTextureFormat.Undefined,
            "bc7" => srgb ? GpuTextureFormat.Bc7RgbaUnormSrgb : GpuTextureFormat.Bc7RgbaUnorm,
            "bc3" => srgb ? GpuTextureFormat.Bc3RgbaUnormSrgb : GpuTextureFormat.Bc3RgbaUnorm,
            "bc1" => srgb ? GpuTextureFormat.Bc1RgbaUnormSrgb : GpuTextureFormat.Bc1RgbaUnorm,
            "astc4x4" => srgb ? GpuTextureFormat.Astc4x4UnormSrgb : GpuTextureFormat.Astc4x4Unorm,
            _ => throw new InvalidDataException($"Unknown texture compression \"{compression}\"."),
        };
    }

    /// <summary>Decodes and bakes a PNG or JPEG as a full-page wrapped mipmapped texture for 3D materials.</summary>
    public static byte[] BakeWrappedTexture(
        string name,
        ReadOnlySpan<byte> bytes,
        TextureColorSpace colorSpace,
        SamplerKind sampler) =>
        BakeTexture(DecodeImage(name, bytes), colorSpace, TextureUsage.Wrap, sampler);

    private static async Task<IReadOnlyDictionary<string, byte[]>> ImportAsync(ImportContext ctx)
    {
        JsonObject s = ctx.Settings;
        InvalidOperationException Invalid(string why) =>
            new($"Import Settings of \"{ctx.Path}\" are invalid: {why}.");

        float pixelsPerUnit = (float)ReadNumber(s["pixelsPerUnit"]);
        if (!float.IsFinite(pixelsPerUnit) || pixelsPerUnit <= 0f)
            throw Invalid("pixelsPerUnit must be positive");

        byte[] sourceBytes = await ctx.ReadAsync(ctx.Path).ConfigureAwait(false);
        DecodedImage image = DecodeImage(ctx.Path, sourceBytes);
        int width = image.Width;
        int height = image.Height;

        TextureColorSpace colorSpace = BakedTextureCodec.ParseColorSpace(ReadString(s["colorSpace"]));
        bool isSquarePow2 = width == height && width > 0 && (width & (width - 1)) == 0;
        TextureUsage usage = s["usage"] is not null
            ? BakedTextureCodec.ParseUsage(ReadString(s["usage"]))
            : (isSquarePow2 ? TextureUsage.Wrap : TextureUsage.Atlas);
        SamplerKind? explicitSampler = s["sampler"] is not null
            ? SamplerKindExtensions.Parse(ReadString(s["sampler"]))
            : null;
        SamplerKind sampler = explicitSampler
            ?? (usage == TextureUsage.Wrap ? SamplerKind.LinearRepeat : SamplerKind.LinearClamp);

        var anchorArr = s["anchor"]!.AsArray();
        var anchor = ((float)ReadNumber(anchorArr[0]), (float)ReadNumber(anchorArr[1]));
        (int, int, int, int)? nineSlice = ReadNineSlice(s["nineSlice"]);
        GpuTextureFormat targetFormat = s["compression"] is not null
            ? ResolveCompressionFormat(ReadString(s["compression"]), colorSpace)
            : GpuTextureFormat.Undefined;

        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [""] = BakeTexture(image, colorSpace, usage, sampler, pixelsPerUnit, anchor, nineSlice, targetFormat),
        };

        if (s["slices"] is JsonArray slices)
        {
            for (int i = 0; i < slices.Count; i++)
            {
                string at = $"slices[{i}]";
                var slice = slices[i]!.AsObject();
                string sliceName = ReadString(slice["name"]);
                if (sliceName.IndexOfAny(ForbiddenSliceNameChars) >= 0)
                    throw Invalid($"{at}.name \"{sliceName}\" cannot hold \"#\", \":\" or \"\\\"");

                string assetName = $"frame/{sliceName}";
                if (assets.ContainsKey(assetName))
                    throw Invalid($"{at}.name \"{sliceName}\" is taken");

                var rectArr = slice["rect"]!.AsArray();
                double rx = ReadNumber(rectArr[0]);
                double ry = ReadNumber(rectArr[1]);
                double rw = ReadNumber(rectArr[2]);
                double rh = ReadNumber(rectArr[3]);
                bool allInt = IsWhole(rx) && IsWhole(ry) && IsWhole(rw) && IsWhole(rh);
                int x = (int)rx, y = (int)ry, w = (int)rw, h = (int)rh;
                if (!allInt || x < 0 || y < 0 || w <= 0 || h <= 0 || (long)x + w > width || (long)y + h > height)
                    throw Invalid($"{at}.rect must lie within the {width}x{height} image");

                byte[] cropped = new byte[checked(w * h * 4)];
                int rowBytes = w * 4;
                for (int row = 0; row < h; row++)
                {
                    int from = ((y + row) * width + x) * 4;
                    Buffer.BlockCopy(image.Pixels, from, cropped, row * rowBytes, rowBytes);
                }

                (float, float)? sliceAnchor = slice["anchor"] is JsonArray sa
                    ? ((float)ReadNumber(sa[0]), (float)ReadNumber(sa[1]))
                    : null;
                (int, int, int, int)? sliceNine = ReadNineSlice(slice["nineSlice"]);

                assets[assetName] = BakeTexture(
                    new DecodedImage(w, h, cropped),
                    colorSpace,
                    TextureUsage.Atlas,
                    explicitSampler ?? SamplerKind.LinearClamp,
                    pixelsPerUnit,
                    sliceAnchor,
                    sliceNine);
            }
        }

        return assets;
    }

    private static bool IsWhole(double v) => double.IsFinite(v) && Math.Truncate(v) == v && v is >= int.MinValue and <= int.MaxValue;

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
