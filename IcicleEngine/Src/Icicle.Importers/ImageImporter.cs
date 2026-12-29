using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Importers;

/// <summary>
/// Pure managed PNG/JPEG importer (<c>icicle.image</c>) producing <see cref="BakedTexture"/>
/// assets with mip chains for <c>wrap</c> ones, optional GPU block compression, atlas textures, and optional sprite-sheet slices.
/// </summary>
public static class ImageImporter
{
    public const string Id = "icicle.image";
    public const int Version = 8;

    private static readonly char[] ForbiddenSliceNameChars = ['#', ':', '\\'];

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
                ["streaming"] = new JsonObject { ["type"] = "boolean" },
                ["pixelsPerUnit"] = new JsonObject { ["type"] = "number" },
                ["anchor"] = ImporterSettings.NumbersSchema(2),
                ["nineSlice"] = ImporterSettings.NumbersSchema(4),
                ["slices"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["name"] = new JsonObject { ["type"] = "string" },
                            ["rect"] = ImporterSettings.NumbersSchema(4),
                            ["anchor"] = ImporterSettings.NumbersSchema(2),
                            ["nineSlice"] = ImporterSettings.NumbersSchema(4),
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

    /// <summary>
    /// Encodes a decoded RGBA8 image into a <see cref="BakedTexture"/> byte payload. The large levels of a <c>wrap</c> Texture
    /// go to <paramref name="emitTile"/> if given, under chunk ids that begin with <paramref name="tiles"/>.
    /// </summary>
    public static byte[] BakeTexture(
        DecodedImage image,
        TextureColorSpace colorSpace,
        TextureUsage usage,
        SamplerKind sampler,
        float pixelsPerUnit = 100f,
        (float X, float Y)? anchor = null,
        (int Left, int Top, int Right, int Bottom)? nineSlice = null,
        GpuTextureFormat format = GpuTextureFormat.Undefined,
        string tiles = "texture",
        Action<string, byte[]>? emitTile = null)
    {
        byte[][] levels;
        int width;
        int height;
        if (usage == TextureUsage.Wrap)
        {
            (width, height) = MipmapGenerator.ChooseSize(image.Width, image.Height);
            bool nearest = sampler is SamplerKind.NearestRepeat or SamplerKind.NearestClamp;
            levels = MipmapGenerator.GenerateMipChain(
                image.Pixels,
                image.Width,
                image.Height,
                width,
                height,
                nearest: nearest,
                srgb: colorSpace == TextureColorSpace.Srgb);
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

        var baked = new BakedTexture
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
        };
        return BakedTextureCodec.Encode(emitTile is null ? baked : TextureTile.Split(baked, tiles, emitTile));
    }

    /// <summary>
    /// The format of <paramref name="compression"/>. Unless it is named, a <c>wrap</c> Texture over 256 texels is BC7, but not
    /// one whose texels are to be seen one by one.
    /// </summary>
    private static GpuTextureFormat ResolveCompressionFormat(
        string? compression, DecodedImage image, TextureColorSpace colorSpace, TextureUsage usage, SamplerKind sampler)
    {
        bool srgb = colorSpace == TextureColorSpace.Srgb;
        var (width, height) = MipmapGenerator.ChooseSize(image.Width, image.Height);
        bool large = usage == TextureUsage.Wrap && !sampler.IsNearest() && Math.Max(width, height) > 256;
        return compression switch
        {
            null when large => srgb ? GpuTextureFormat.Bc7RgbaUnormSrgb : GpuTextureFormat.Bc7RgbaUnorm,
            null or "none" => GpuTextureFormat.Undefined,
            "bc7" => srgb ? GpuTextureFormat.Bc7RgbaUnormSrgb : GpuTextureFormat.Bc7RgbaUnorm,
            "bc3" => srgb ? GpuTextureFormat.Bc3RgbaUnormSrgb : GpuTextureFormat.Bc3RgbaUnorm,
            "bc1" => srgb ? GpuTextureFormat.Bc1RgbaUnormSrgb : GpuTextureFormat.Bc1RgbaUnorm,
            "astc4x4" => srgb ? GpuTextureFormat.Astc4x4UnormSrgb : GpuTextureFormat.Astc4x4Unorm,
            _ => throw new InvalidDataException($"Unknown texture compression \"{compression}\"."),
        };
    }

    /// <summary>Decodes and bakes a PNG or JPEG as a wrapped mipmapped texture for 3D materials (<see cref="BakeTexture"/>).</summary>
    public static byte[] BakeWrappedTexture(
        string name,
        ReadOnlySpan<byte> bytes,
        TextureColorSpace colorSpace,
        SamplerKind sampler,
        Action<string, byte[]>? emitTile)
    {
        var image = DecodeImage(name, bytes);
        var format = ResolveCompressionFormat(null, image, colorSpace, TextureUsage.Wrap, sampler);
        return BakeTexture(image, colorSpace, TextureUsage.Wrap, sampler, format: format, tiles: name, emitTile: emitTile);
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> ImportAsync(ImportContext ctx)
    {
        JsonFields s = ctx.Settings;
        InvalidOperationException Invalid(string why) =>
            new($"Import Settings of \"{ctx.Path}\" are invalid: {why}.");

        float pixelsPerUnit = ImporterSettings.PixelsPerUnit(ctx);

        byte[] sourceBytes = await ctx.ReadAsync(ctx.Path).ConfigureAwait(false);
        DecodedImage image = DecodeImage(ctx.Path, sourceBytes);
        int width = image.Width;
        int height = image.Height;

        TextureColorSpace colorSpace = BakedTextureCodec.ParseColorSpace(s.String("colorSpace"));
        var (usage, sampler, anchor) = ImporterSettings.MainTexture(ctx, width, height, colorSpace);
        (int, int, int, int)? nineSlice = ImporterSettings.NineSlice(s);
        GpuTextureFormat targetFormat = ResolveCompressionFormat(s.StringOrNull("compression"), image, colorSpace, usage, sampler);

        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [""] = BakeTexture(image, colorSpace, usage, sampler, pixelsPerUnit, anchor, nineSlice, targetFormat, emitTile: ImporterSettings.TilesOf(ctx)),
        };

        if (s.ObjectsOrNull("slices") is { } slices)
        {
            for (int i = 0; i < slices.Length; i++)
            {
                string at = $"slices[{i}]";
                var slice = slices[i];
                string sliceName = slice.String("name");
                if (sliceName.IndexOfAny(ForbiddenSliceNameChars) >= 0)
                    throw Invalid($"{at}.name \"{sliceName}\" cannot hold \"#\", \":\" or \"\\\"");

                string assetName = $"frame/{sliceName}";
                if (assets.ContainsKey(assetName))
                    throw Invalid($"{at}.name \"{sliceName}\" is taken");

                double[] rect = slice.Numbers("rect");
                double rx = rect[0], ry = rect[1], rw = rect[2], rh = rect[3];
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

                (float, float)? sliceAnchor = slice.FloatsOrNull("anchor", 2) is { } sa ? (sa[0], sa[1]) : null;
                (int, int, int, int)? sliceNine = ImporterSettings.NineSlice(slice);

                assets[assetName] = BakeTexture(
                    new DecodedImage(w, h, cropped),
                    colorSpace,
                    TextureUsage.Atlas,
                    s.StringOrNull("sampler") is null ? SamplerKind.LinearClamp : sampler,
                    pixelsPerUnit,
                    sliceAnchor,
                    sliceNine);
            }
        }

        return assets;
    }

    private static bool IsWhole(double v) => double.IsFinite(v) && Math.Truncate(v) == v && v is >= int.MinValue and <= int.MaxValue;
}
