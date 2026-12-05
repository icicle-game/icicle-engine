using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>8-bit RGBA image stored row by row from the top (<c>Width * Height * 4</c> bytes).</summary>
public sealed record RgbaImage(int Width, int Height, byte[] Data);

/// <summary>Thin host adapter over <see cref="PngCodec"/> with CRC-32 verification enabled on decode.</summary>
public static class NativePng
{
    public static uint Crc32(ReadOnlySpan<byte> bytes) => PngCodec.ComputeCrc32(bytes);

    /// <summary>Encodes an 8-bit RGBA image into a PNG with unfiltered rows.</summary>
    public static byte[] Encode(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(image.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(image.Height);
        var expected = checked(image.Width * 4 * image.Height);
        if (image.Data.Length < expected)
            throw new ArgumentException($"Expected at least {expected} RGBA bytes, got {image.Data.Length}.", nameof(image));
        return PngCodec.EncodeRgba8(image.Width, image.Height, image.Data.AsSpan(0, expected));
    }

    /// <summary>Decodes a PNG into 8-bit RGBA pixels, validating chunk CRCs.</summary>
    public static RgbaImage Decode(ReadOnlySpan<byte> png)
    {
        var (width, height, pixels) = PngCodec.DecodeRgba8(png, verifyCrc: true);
        return new RgbaImage(width, height, pixels);
    }
}
