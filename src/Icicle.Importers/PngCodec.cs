namespace Icicle.Importers;

/// <summary>Pure managed PNG decoder (to RGBA8) and RGBA8 PNG encoder delegating to <see cref="Core.PngCodec"/>.</summary>
public static class PngCodec
{
    public static bool IsPng(ReadOnlySpan<byte> bytes) => Core.PngCodec.IsPng(bytes);

    public static DecodedImage Decode(ReadOnlySpan<byte> bytes)
    {
        var (width, height, pixels) = Core.PngCodec.DecodeRgba8(bytes);
        return new DecodedImage(width, height, pixels);
    }

    /// <summary>Encodes tightly packed top-down 8-bit RGBA pixels as a standard PNG with valid CRC32 chunks.</summary>
    public static byte[] EncodeRgba8(int width, int height, ReadOnlySpan<byte> rgba) =>
        Core.PngCodec.EncodeRgba8(width, height, rgba);
}
