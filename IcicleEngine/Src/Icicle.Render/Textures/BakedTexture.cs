using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Icicle.Gpu;

namespace Icicle.Render.Textures;

/// <summary>How a texture is placed on the GPU: whole page with mips (<see cref="Wrap"/>) or packed atlas region (<see cref="Atlas"/>).</summary>
public enum TextureUsage
{
    Wrap,
    Atlas,
}

public enum TextureColorSpace
{
    Srgb,
    Linear,
}

/// <summary>A texture's baked pixel or compressed-block pyramid and placement/sampling metadata.</summary>
public sealed record BakedTexture
{
    public required TextureColorSpace ColorSpace { get; init; }
    public required TextureUsage Usage { get; init; }
    public required SamplerKind Sampler { get; init; }
    public required (int Width, int Height) SourceSize { get; init; }
    public float PixelsPerUnit { get; init; } = 100f;
    public (float X, float Y) Anchor { get; init; } = (0.5f, 0.5f);
    public (int Left, int Top, int Right, int Bottom)? NineSlice { get; init; }
    /// <summary>The width of the finest level in pixels.</summary>
    public required int Width { get; init; }
    /// <summary>The height of the finest level in pixels.</summary>
    public required int Height { get; init; }

    /// <summary>The mip levels from <see cref="FirstLevel"/> on.</summary>
    public required IReadOnlyList<byte[]> Levels { get; init; }

    /// <summary>The finest of <see cref="Levels"/>; the finer ones, if any, are stored in <see cref="TextureTile"/>s.</summary>
    public int FirstLevel { get; init; }

    /// <summary>What the chunk ids of its tiles begin with; null when <see cref="Levels"/> has every level.</summary>
    public string? Tiles { get; init; }
    public GpuTextureFormat Format { get; init; } = GpuTextureFormat.Undefined;

    /// <summary>How the pixels are stored: <see cref="Format"/>, or four bytes per pixel when that says nothing.</summary>
    public GpuTextureFormat EffectiveFormat => Format != GpuTextureFormat.Undefined
        ? Format
        : (ColorSpace == TextureColorSpace.Srgb ? GpuTextureFormat.Rgba8UnormSrgb : GpuTextureFormat.Rgba8Unorm);

    /// <summary>The size of the first of <see cref="Levels"/>.</summary>
    public (int Width, int Height) FirstSize => (Math.Max(1, Width >> FirstLevel), Math.Max(1, Height >> FirstLevel));
}

/// <summary>AOT-safe binary codec for <see cref="BakedTexture"/>.</summary>
public static class BakedTextureCodec
{
    private static int Pad4(int n) => (n + 3) & ~3;

    public static string ToWireName(this TextureUsage usage) => usage switch
    {
        TextureUsage.Wrap => "wrap",
        TextureUsage.Atlas => "atlas",
        _ => throw new ArgumentOutOfRangeException(nameof(usage)),
    };

    public static TextureUsage ParseUsage(string value) => value switch
    {
        "wrap" => TextureUsage.Wrap,
        "atlas" => TextureUsage.Atlas,
        _ => throw new InvalidDataException($"Unknown texture usage \"{value}\"."),
    };

    public static string ToWireName(this TextureColorSpace cs) => cs switch
    {
        TextureColorSpace.Srgb => "srgb",
        TextureColorSpace.Linear => "linear",
        _ => throw new ArgumentOutOfRangeException(nameof(cs)),
    };

    public static TextureColorSpace ParseColorSpace(string value) => value switch
    {
        "srgb" => TextureColorSpace.Srgb,
        "linear" => TextureColorSpace.Linear,
        _ => throw new InvalidDataException($"Unknown texture color space \"{value}\"."),
    };

    public static byte[] Encode(BakedTexture texture)
    {
        var buf = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteString("colorSpace", texture.ColorSpace.ToWireName());
            w.WriteString("usage", texture.Usage.ToWireName());
            w.WriteString("sampler", texture.Sampler.ToWireName());
            w.WritePropertyName("sourceSize");
            w.WriteStartArray();
            w.WriteNumberValue(texture.SourceSize.Width);
            w.WriteNumberValue(texture.SourceSize.Height);
            w.WriteEndArray();
            w.WriteNumber("pixelsPerUnit", texture.PixelsPerUnit);
            w.WritePropertyName("anchor");
            w.WriteStartArray();
            w.WriteNumberValue(texture.Anchor.X);
            w.WriteNumberValue(texture.Anchor.Y);
            w.WriteEndArray();
            if (texture.NineSlice is var (l, t, r, b))
            {
                w.WritePropertyName("nineSlice");
                w.WriteStartArray();
                w.WriteNumberValue(l);
                w.WriteNumberValue(t);
                w.WriteNumberValue(r);
                w.WriteNumberValue(b);
                w.WriteEndArray();
            }
            w.WriteNumber("width", texture.Width);
            w.WriteNumber("height", texture.Height);
            w.WriteNumber("levelCount", texture.Levels.Count);
            if (texture.Tiles is not null)
            {
                w.WriteNumber("firstLevel", texture.FirstLevel);
                w.WriteString("tiles", texture.Tiles);
            }
            var defaultFormat = texture.ColorSpace == TextureColorSpace.Srgb
                ? GpuTextureFormat.Rgba8UnormSrgb
                : GpuTextureFormat.Rgba8Unorm;
            var effectiveFormat = texture.EffectiveFormat;
            if (effectiveFormat != defaultFormat)
                w.WriteString("format", effectiveFormat.ToWebGpuString());
            w.WriteEndObject();
        }
        var header = buf.WrittenSpan;
        var start = Pad4(4 + header.Length);
        var total = start;
        foreach (var level in texture.Levels) total += level.Length;
        var output = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(output, (uint)header.Length);
        header.CopyTo(output.AsSpan(4));
        var at = start;
        foreach (var level in texture.Levels)
        {
            level.CopyTo(output, at);
            at += level.Length;
        }
        return output;
    }

    public static BakedTexture Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4)
            throw new InvalidDataException("BakedTexture payload is truncated before the header length.");
        var rawHeaderLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (rawHeaderLen > (uint)(bytes.Length - 4))
            throw new InvalidDataException("BakedTexture header runs past the end of the payload.");
        var headerLen = (int)rawHeaderLen;
        using var doc = JsonDocument.Parse(bytes.Slice(4, headerLen).ToArray());
        var root = doc.RootElement;
        var width = root.GetProperty("width").GetInt32();
        var height = root.GetProperty("height").GetInt32();
        var levelCount = root.GetProperty("levelCount").GetInt32();
        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"BakedTexture has invalid dimensions {width}x{height} with {levelCount} levels.");
        var maxLevels = BitOperations.Log2((uint)Math.Max(width, height)) + 1;
        var tiles = root.TryGetProperty("tiles", out var tilesEl) ? tilesEl.GetString() : null;
        var firstLevel = tiles is null ? 0 : root.GetProperty("firstLevel").GetInt32();
        if (levelCount <= 0 || firstLevel < 0 || levelCount > maxLevels - firstLevel)
            throw new InvalidDataException($"BakedTexture has invalid levelCount {levelCount} from level {firstLevel} for {width}x{height} (expected 1..{maxLevels}).");
        var colorSpace = ParseColorSpace(root.GetProperty("colorSpace").GetString()!);
        var format = GpuTextureFormat.Undefined;
        if (root.TryGetProperty("format", out var fmtEl) && fmtEl.ValueKind == JsonValueKind.String)
        {
            var fmtStr = fmtEl.GetString()!;
            format = GpuEnumExtensions.ParseTextureFormat(fmtStr);
            if (format == GpuTextureFormat.Undefined)
                throw new InvalidDataException($"Unknown BakedTexture format \"{fmtStr}\".");
        }
        var effectiveFormat = format != GpuTextureFormat.Undefined
            ? format
            : (colorSpace == TextureColorSpace.Srgb ? GpuTextureFormat.Rgba8UnormSrgb : GpuTextureFormat.Rgba8Unorm);
        var isSupportedFormat = effectiveFormat is GpuTextureFormat.Rgba8Unorm or GpuTextureFormat.Rgba8UnormSrgb
            || BlockTextureCodec.CanDecode(effectiveFormat);
        if (!isSupportedFormat)
            throw new InvalidDataException($"Unsupported BakedTexture format \"{effectiveFormat.ToWebGpuString()}\".");
        if (effectiveFormat.IsSrgb() != (colorSpace == TextureColorSpace.Srgb))
            throw new InvalidDataException($"BakedTexture format \"{effectiveFormat.ToWebGpuString()}\" does not match colorSpace \"{colorSpace.ToWireName()}\".");
        var (bw, bh, blockBytes) = effectiveFormat.BlockFootprint();
        var srcEl = root.GetProperty("sourceSize");
        var ancEl = root.GetProperty("anchor");
        (int, int, int, int)? nine = null;
        if (root.TryGetProperty("nineSlice", out var nsEl) && nsEl.ValueKind == JsonValueKind.Array && nsEl.GetArrayLength() == 4)
        {
            nine = (nsEl[0].GetInt32(), nsEl[1].GetInt32(), nsEl[2].GetInt32(), nsEl[3].GetInt32());
        }
        var at = Pad4(4 + headerLen);
        if (at > bytes.Length)
            throw new InvalidDataException("BakedTexture payload is truncated before mip data.");
        var levels = new byte[levelCount][];
        for (var i = 0; i < levelCount; i++)
        {
            var mw = Math.Max(1, width >> (firstLevel + i));
            var mh = Math.Max(1, height >> (firstLevel + i));
            long blocksX = (mw + bw - 1L) / bw;
            long blocksY = (mh + bh - 1L) / bh;
            long sizeLong = blocksX * blocksY * blockBytes;
            if (sizeLong < 0 || sizeLong > int.MaxValue || (long)at + sizeLong > bytes.Length)
                throw new InvalidDataException($"BakedTexture mip level {i} ({mw}x{mh}) runs past the end of the payload.");
            var size = (int)sizeLong;
            levels[i] = bytes.Slice(at, size).ToArray();
            at += size;
        }
        return new BakedTexture
        {
            ColorSpace = colorSpace,
            Usage = ParseUsage(root.GetProperty("usage").GetString()!),
            Sampler = SamplerKindExtensions.Parse(root.GetProperty("sampler").GetString()!),
            SourceSize = (srcEl[0].GetInt32(), srcEl[1].GetInt32()),
            PixelsPerUnit = root.GetProperty("pixelsPerUnit").GetSingle(),
            Anchor = (ancEl[0].GetSingle(), ancEl[1].GetSingle()),
            NineSlice = nine,
            Width = width,
            Height = height,
            Levels = levels,
            FirstLevel = firstLevel,
            Tiles = tiles,
            Format = format,
        };
    }
}
