using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using Icicle.Gpu;

namespace Icicle.Render.Features;

/// <summary>A color cube (<c>icicle.colorLut</c>): what each displayed color turns into. <c>Texels</c> are Size³ RGBA half floats, red changes fastest.</summary>
public sealed record ColorLut(int Size, byte[] Texels)
{
    public const int MostPerSide = 65;
    private const int TexelBytes = 8;

    public byte[] Encode()
    {
        var bytes = new byte[4 + Texels.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, Size);
        Texels.CopyTo(bytes, 4);
        return bytes;
    }

    public static ColorLut Decode(ReadOnlySpan<byte> bytes)
    {
        var size = bytes.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : 0;
        if (size is < 2 or > MostPerSide || bytes.Length != 4 + size * size * size * TexelBytes)
            throw new InvalidDataException($"A color LUT of {bytes.Length} bytes cannot hold {size} colors a side.");
        return new(size, bytes[4..].ToArray());
    }

    /// <summary>Reads the text of a <c>.cube</c> file with a 3D LUT over colors from 0 to 1.</summary>
    public static ColorLut ParseCube(string text)
    {
        var size = 0;
        byte[] texels = [];
        var read = 0;
        foreach (var raw in text.AsSpan().TrimStart('\uFEFF').EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty || line[0] == '#' || line.StartsWith("TITLE")) continue;
            if (line.StartsWith("LUT_1D_SIZE")) throw new InvalidDataException("It has a 1D LUT. Only 3D LUTs are read.");
            if (line.StartsWith("LUT_3D_SIZE"))
            {
                if (size != 0) throw new InvalidDataException($"\"{line}\" gives the size a second time.");
                if (!int.TryParse(line["LUT_3D_SIZE".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out size) || size is < 2 or > MostPerSide)
                    throw new InvalidDataException($"\"{line}\": a LUT has from 2 to {MostPerSide} colors a side.");
                texels = new byte[size * size * size * TexelBytes];
                continue;
            }
            if (line.StartsWith("LUT_3D_INPUT_RANGE"))
            {
                if (Three($"{line["LUT_3D_INPUT_RANGE".Length..]} 0") != Vector3.UnitY)
                    throw new InvalidDataException($"\"{line}\": only LUTs over colors from 0 to 1 are read.");
                continue;
            }
            if (line.StartsWith("DOMAIN_MIN") || line.StartsWith("DOMAIN_MAX"))
            {
                if (Three(line["DOMAIN_MIN".Length..]) != (line.StartsWith("DOMAIN_MIN") ? Vector3.Zero : Vector3.One))
                    throw new InvalidDataException($"\"{line}\": only LUTs over colors from 0 to 1 are read.");
                continue;
            }
            if (size == 0) throw new InvalidDataException($"\"{line}\" comes before LUT_3D_SIZE.");
            if (read == texels.Length) throw new InvalidDataException($"It has more than {size}³ colors.");
            var color = Three(line);
            BinaryPrimitives.WriteHalfLittleEndian(texels.AsSpan(read), (Half)color.X);
            BinaryPrimitives.WriteHalfLittleEndian(texels.AsSpan(read + 2), (Half)color.Y);
            BinaryPrimitives.WriteHalfLittleEndian(texels.AsSpan(read + 4), (Half)color.Z);
            BinaryPrimitives.WriteHalfLittleEndian(texels.AsSpan(read + 6), Half.One);
            read += TexelBytes;
        }
        if (size == 0) throw new InvalidDataException("It has no LUT_3D_SIZE.");
        if (read < texels.Length) throw new InvalidDataException($"It has {read / TexelBytes} of {size}³ colors.");
        return new(size, texels);
    }

    private static Vector3 Three(ReadOnlySpan<char> line)
    {
        Span<float> v = stackalloc float[3];
        var n = 0;
        foreach (var part in line.SplitAny(' ', '\t'))
        {
            var word = line[part];
            if (word.IsEmpty) continue;
            if (n == 3 || !float.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out v[n]) || !float.IsFinite(v[n]))
                throw new InvalidDataException($"\"{line}\" is not three numbers.");
            n++;
        }
        return n == 3 ? new(v) : throw new InvalidDataException($"\"{line}\" is not three numbers.");
    }
}

/// <summary>What a View keeps of the LUT it shows: a texture that is written when the LUT is another one.</summary>
internal sealed class ColorLutTexture(GpuSession session) : IDisposable
{
    private ColorLut? _shown;
    private IGpuTexture? _texture;

    public IGpuTexture Of(ColorLut lut)
    {
        if (_texture is not null && ReferenceEquals(lut, _shown)) return _texture;
        Dispose();
        var side = (uint)lut.Size;
        _texture = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.colorLut",
            Dimension = GpuTextureDimension.D3,
            Format = GpuTextureFormat.Rgba16Float,
            Size = new GpuExtent3D(side, side, side),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
        });
        session.Device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo { Texture = _texture }, lut.Texels, new GpuTexelCopyBufferLayout { BytesPerRow = side * 8, RowsPerImage = side }, new GpuExtent3D(side, side, side));
        _shown = lut;
        return _texture;
    }

    public void Dispose()
    {
        _texture?.Destroy();
        _texture?.Dispose();
        _texture = null;
    }
}
