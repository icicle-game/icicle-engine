using Icicle.Core;
using Icicle.UI;

namespace Icicle.Editor.Inspector;

/// <summary>PNG header reader and RGBA8 decoder for editor thumbnails and previews, backed by <see cref="PngCodec"/>.</summary>
public static class PngDecoder
{
    private const int MaxDimension = 16384;

    /// <summary>Parses the <c>IHDR</c> chunk from PNG bytes, returning <see langword="false"/> if malformed.</summary>
    public static bool TryReadInfo(ReadOnlySpan<byte> bytes, out PngInfo info) =>
        PngCodec.TryReadInfo(bytes, out info, MaxDimension);

    /// <summary>Decodes an inline base64 PNG returned by <c>render.thumbnail</c>.</summary>
    public static RgbaImage DecodeRgba(string base64)
    {
        ArgumentNullException.ThrowIfNull(base64);
        return DecodeRgba(Convert.FromBase64String(base64));
    }

    /// <summary>Decodes a PNG image into straight RGBA8 pixel bytes.</summary>
    public static RgbaImage DecodeRgba(ReadOnlySpan<byte> bytes)
    {
        if (!TryReadInfo(bytes, out _))
            throw new InvalidDataException("Invalid PNG header.");
        var (width, height, pixels) = PngCodec.DecodeRgba8(bytes);
        return new RgbaImage(width, height, pixels);
    }
}
