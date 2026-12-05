using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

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

/// <summary>A texture's baked RGBA8 pixel pyramid and placement/sampling metadata.</summary>
public sealed record BakedTexture
{
    public required TextureColorSpace ColorSpace { get; init; }
    public required TextureUsage Usage { get; init; }
    public required SamplerKind Sampler { get; init; }
    public required (int Width, int Height) SourceSize { get; init; }
    public float PixelsPerUnit { get; init; } = 100f;
    public (float X, float Y) Anchor { get; init; } = (0.5f, 0.5f);
    public (int Left, int Top, int Right, int Bottom)? NineSlice { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required IReadOnlyList<byte[]> Levels { get; init; }
}

/// <summary>AOT-safe binary codec for <see cref="BakedTexture"/>.</summary>
public static class BakedTextureCodec
{
    private const int MaxMipLevels = 16;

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
            throw new InvalidDataException("Baked texture payload is truncated.");
        var rawHeaderLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (rawHeaderLen > (uint)(bytes.Length - 4))
            throw new InvalidDataException("Baked texture header extends past end of payload.");
        var headerLen = (int)rawHeaderLen;
        var atLong = (4L + rawHeaderLen + 3L) & ~3L;
        if (atLong > bytes.Length)
            throw new InvalidDataException("Baked texture payload ends inside header padding.");

        using var doc = JsonDocument.Parse(bytes.Slice(4, headerLen).ToArray());
        var root = doc.RootElement;
        var width = root.GetProperty("width").GetInt32();
        var height = root.GetProperty("height").GetInt32();
        var levelCount = root.GetProperty("levelCount").GetInt32();
        if (width < 1 || height < 1)
            throw new InvalidDataException($"Baked texture dimensions {width}x{height} must be positive.");
        var maxLevels = 1 + BitOperations.Log2((uint)Math.Max(width, height));
        if (levelCount < 1 || levelCount > MaxMipLevels || levelCount > maxLevels)
            throw new InvalidDataException($"Invalid baked texture levelCount {levelCount} for {width}x{height}.");

        var remaining = (long)bytes.Length - atLong;
        long totalMipBytes = 0;
        for (var i = 0; i < levelCount; i++)
        {
            var mw = i < 31 ? Math.Max(1, width >> i) : 1;
            var mh = i < 31 ? Math.Max(1, height >> i) : 1;
            long levelBytes;
            try
            {
                levelBytes = checked((long)mw * mh * 4L);
                totalMipBytes = checked(totalMipBytes + levelBytes);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"Baked texture mip {i} byte size overflows.", ex);
            }
            if (totalMipBytes > remaining)
                throw new InvalidDataException($"Baked texture mip data ({totalMipBytes} bytes) exceeds remaining {remaining} bytes.");
        }

        var srcEl = root.GetProperty("sourceSize");
        var ancEl = root.GetProperty("anchor");
        (int, int, int, int)? nine = null;
        if (root.TryGetProperty("nineSlice", out var nsEl) && nsEl.ValueKind == JsonValueKind.Array && nsEl.GetArrayLength() == 4)
        {
            nine = (nsEl[0].GetInt32(), nsEl[1].GetInt32(), nsEl[2].GetInt32(), nsEl[3].GetInt32());
        }
        var at = (int)atLong;
        var levels = new byte[levelCount][];
        for (var i = 0; i < levelCount; i++)
        {
            var mw = i < 31 ? Math.Max(1, width >> i) : 1;
            var mh = i < 31 ? Math.Max(1, height >> i) : 1;
            var size = checked((int)((long)mw * mh * 4L));
            levels[i] = bytes.Slice(at, size).ToArray();
            at = checked(at + size);
        }
        return new BakedTexture
        {
            ColorSpace = ParseColorSpace(root.GetProperty("colorSpace").GetString()!),
            Usage = ParseUsage(root.GetProperty("usage").GetString()!),
            Sampler = SamplerKindExtensions.Parse(root.GetProperty("sampler").GetString()!),
            SourceSize = (srcEl[0].GetInt32(), srcEl[1].GetInt32()),
            PixelsPerUnit = root.GetProperty("pixelsPerUnit").GetSingle(),
            Anchor = (ancEl[0].GetSingle(), ancEl[1].GetSingle()),
            NineSlice = nine,
            Width = width,
            Height = height,
            Levels = levels,
        };
    }
}
