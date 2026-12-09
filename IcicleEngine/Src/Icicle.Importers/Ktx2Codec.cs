using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Importers;

/// <summary>Decoded KTX2 v2.0 2D texture metadata and per-mip payload bytes.</summary>
public sealed record Ktx2Texture(
    int Width,
    int Height,
    GpuTextureFormat Format,
    IReadOnlyList<byte[]> Levels);

/// <summary>
/// Pure managed KTX2 v2.0 container decoder and encoder supporting uncompressed (scheme 0)
/// and ZLIB supercompression (scheme 3) for RGBA8, BC1, BC3, BC4, BC5, BC7, and ASTC 4x4.
/// </summary>
public static class Ktx2Codec
{
    private const int HeaderBytes = 80;
    private const int LevelIndexEntryBytes = 24;
    private const long MaxPixels = 64L * 1024L * 1024L;
    private const long MaxTotalUncompressedBytes = 256L * 1024L * 1024L;
    private const long MaxDeflateExpansionRatio = 1032L;
    private const uint SupercompressionNone = 0u;
    private const uint SupercompressionBasisLz = 1u;
    private const uint SupercompressionZstd = 2u;
    private const uint SupercompressionZlib = 3u;

    private static ReadOnlySpan<byte> Magic => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsKtx2(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= Magic.Length && bytes[..Magic.Length].SequenceEqual(Magic);

    public static bool TryMapVkFormat(uint vkFormat, out GpuTextureFormat format)
    {
        format = vkFormat switch
        {
            37u => GpuTextureFormat.Rgba8Unorm,
            43u => GpuTextureFormat.Rgba8UnormSrgb,
            131u or 133u => GpuTextureFormat.Bc1RgbaUnorm,
            132u or 134u => GpuTextureFormat.Bc1RgbaUnormSrgb,
            137u => GpuTextureFormat.Bc3RgbaUnorm,
            138u => GpuTextureFormat.Bc3RgbaUnormSrgb,
            139u => GpuTextureFormat.Bc4RUnorm,
            140u => GpuTextureFormat.Bc4RSnorm,
            141u => GpuTextureFormat.Bc5RgUnorm,
            142u => GpuTextureFormat.Bc5RgSnorm,
            145u => GpuTextureFormat.Bc7RgbaUnorm,
            146u => GpuTextureFormat.Bc7RgbaUnormSrgb,
            157u => GpuTextureFormat.Astc4x4Unorm,
            158u => GpuTextureFormat.Astc4x4UnormSrgb,
            _ => GpuTextureFormat.Undefined,
        };
        return format != GpuTextureFormat.Undefined;
    }

    public static uint ToVkFormat(GpuTextureFormat format) => format switch
    {
        GpuTextureFormat.Rgba8Unorm => 37u,
        GpuTextureFormat.Rgba8UnormSrgb => 43u,
        GpuTextureFormat.Bc1RgbaUnorm => 133u,
        GpuTextureFormat.Bc1RgbaUnormSrgb => 134u,
        GpuTextureFormat.Bc3RgbaUnorm => 137u,
        GpuTextureFormat.Bc3RgbaUnormSrgb => 138u,
        GpuTextureFormat.Bc4RUnorm => 139u,
        GpuTextureFormat.Bc4RSnorm => 140u,
        GpuTextureFormat.Bc5RgUnorm => 141u,
        GpuTextureFormat.Bc5RgSnorm => 142u,
        GpuTextureFormat.Bc7RgbaUnorm => 145u,
        GpuTextureFormat.Bc7RgbaUnormSrgb => 146u,
        GpuTextureFormat.Astc4x4Unorm => 157u,
        GpuTextureFormat.Astc4x4UnormSrgb => 158u,
        _ => throw new NotSupportedException($"KTX2 encoding is not supported for format {format.ToWebGpuString()}."),
    };

    public static Ktx2Texture Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderBytes)
            throw new InvalidDataException("KTX2 payload is truncated before the 80-byte header.");
        if (!IsKtx2(bytes))
            throw new InvalidDataException("Invalid KTX2 file signature.");

        var vkFormat = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        var pixelWidth = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(20, 4));
        var pixelHeight = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(24, 4));
        var pixelDepth = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4));
        var layerCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(32, 4));
        var faceCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(36, 4));
        var rawLevelCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(40, 4));
        var supercompression = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(44, 4));

        if (supercompression != SupercompressionNone && supercompression != SupercompressionZlib)
        {
            var schemeName = supercompression switch
            {
                SupercompressionBasisLz => "BasisLZ (1)",
                SupercompressionZstd => "Zstandard (2)",
                _ => $"scheme {supercompression}",
            };
            throw new InvalidDataException($"Unsupported KTX2 supercompression scheme: {schemeName}.");
        }

        if (!TryMapVkFormat(vkFormat, out var format))
            throw new InvalidDataException($"Unsupported KTX2 VkFormat {vkFormat}.");

        if (pixelWidth == 0 || pixelHeight == 0 || pixelWidth > 16384 || pixelHeight > 16384 ||
            (long)pixelWidth * pixelHeight > MaxPixels)
            throw new InvalidDataException($"Unsupported KTX2 2D dimensions {pixelWidth}x{pixelHeight}.");
        if (pixelDepth > 1)
            throw new InvalidDataException($"3D KTX2 textures (pixelDepth={pixelDepth}) are not supported.");
        if (layerCount > 1)
            throw new InvalidDataException($"KTX2 texture arrays (layerCount={layerCount}) are not supported.");
        if (faceCount != 1)
            throw new InvalidDataException($"KTX2 cubemaps and multi-face textures (faceCount={faceCount}) are not supported.");

        var levelCount = rawLevelCount == 0 ? 1u : rawLevelCount;
        var maxLevels = (uint)(BitOperations.Log2(Math.Max(pixelWidth, pixelHeight)) + 1);
        if (levelCount > maxLevels)
            throw new InvalidDataException($"KTX2 levelCount {levelCount} exceeds maximum mip depth {maxLevels} for {pixelWidth}x{pixelHeight}.");

        var levelIndexEnd = HeaderBytes + (long)levelCount * LevelIndexEntryBytes;
        if (levelIndexEnd > bytes.Length)
            throw new InvalidDataException("KTX2 level index runs past the end of the file.");

        var width = (int)pixelWidth;
        var height = (int)pixelHeight;

        // Pre-validate every mip index entry before allocating or inflating any level.
        long totalUncompressed = 0;
        for (var i = 0; i < (int)levelCount; i++)
        {
            var entryOff = HeaderBytes + i * LevelIndexEntryBytes;
            var byteOffset = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(entryOff, 8));
            var byteLength = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(entryOff + 8, 8));
            var uncompressedLen = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(entryOff + 16, 8));

            if (byteOffset < (ulong)levelIndexEnd || byteOffset > (ulong)bytes.Length || byteLength > (ulong)bytes.Length - byteOffset)
                throw new InvalidDataException($"KTX2 mip level {i} payload runs out of bounds.");

            var mw = Math.Max(1, width >> i);
            var mh = Math.Max(1, height >> i);
            var expectedBytes = (ulong)BlockTextureCodec.EncodedByteLength(mw, mh, format);
            if (uncompressedLen != expectedBytes)
                throw new InvalidDataException($"KTX2 mip level {i} ({mw}x{mh}) declares {uncompressedLen} bytes, expected {expectedBytes}.");

            totalUncompressed += (long)expectedBytes;
            if (totalUncompressed > MaxTotalUncompressedBytes)
                throw new InvalidDataException($"KTX2 total uncompressed size ({totalUncompressed} bytes) exceeds maximum of {MaxTotalUncompressedBytes} bytes.");

            if (supercompression == SupercompressionNone)
            {
                if (byteLength != expectedBytes)
                    throw new InvalidDataException($"KTX2 uncompressed mip level {i} has {byteLength} bytes, expected {expectedBytes}.");
            }
            else if (byteLength == 0 || (long)byteLength * MaxDeflateExpansionRatio < (long)expectedBytes)
            {
                throw new InvalidDataException($"KTX2 ZLIB mip level {i} compressed size {byteLength} cannot expand to {expectedBytes} bytes.");
            }
        }

        var levels = new byte[levelCount][];
        for (var i = 0; i < (int)levelCount; i++)
        {
            var entryOff = HeaderBytes + i * LevelIndexEntryBytes;
            var byteOffset = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(entryOff, 8));
            var byteLength = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(entryOff + 8, 8));
            var expectedBytes = (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(entryOff + 16, 8));
            var slice = bytes.Slice((int)byteOffset, (int)byteLength);
            levels[i] = supercompression == SupercompressionNone
                ? slice.ToArray()
                : InflateZlibExact(slice, expectedBytes, i);
        }

        return new Ktx2Texture(width, height, format, levels);
    }

    public static byte[] Encode(
        int width,
        int height,
        GpuTextureFormat format,
        IReadOnlyList<byte[]> levels,
        bool zlibCompress = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(levels);
        if (levels.Count == 0)
            throw new ArgumentException("KTX2 requires at least one mip level.", nameof(levels));

        var vkFormat = ToVkFormat(format);
        var levelCount = levels.Count;
        var stored = new byte[levelCount][];
        for (var i = 0; i < levelCount; i++)
        {
            var mw = Math.Max(1, width >> i);
            var mh = Math.Max(1, height >> i);
            var expected = BlockTextureCodec.EncodedByteLength(mw, mh, format);
            if (levels[i].Length != expected)
                throw new ArgumentException($"Mip level {i} ({mw}x{mh}) expected {expected} bytes for {format.ToWebGpuString()}, got {levels[i].Length}.", nameof(levels));
            stored[i] = zlibCompress ? CompressZlib(levels[i]) : levels[i];
        }

        // KTX2 stores level payloads from smallest mip to largest mip, 16-byte aligned when uncompressed.
        var align = zlibCompress ? 1 : 16;
        var cursor = HeaderBytes + levelCount * LevelIndexEntryBytes;
        var offsets = new int[levelCount];
        for (var i = levelCount - 1; i >= 0; i--)
        {
            if (align > 1)
                cursor = (cursor + align - 1) & ~(align - 1);
            offsets[i] = cursor;
            cursor += stored[i].Length;
        }

        var output = new byte[cursor];
        Magic.CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12, 4), vkFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), 1u); // typeSize = 1 for block & 8-bit formats
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(20, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(28, 4), 0u); // 2D texture
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(32, 4), 0u); // non-array
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(36, 4), 1u); // single face
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(40, 4), (uint)levelCount);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(44, 4), zlibCompress ? SupercompressionZlib : SupercompressionNone);

        for (var i = 0; i < levelCount; i++)
        {
            var entryOff = HeaderBytes + i * LevelIndexEntryBytes;
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(entryOff, 8), (ulong)offsets[i]);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(entryOff + 8, 8), (ulong)stored[i].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(entryOff + 16, 8), (ulong)levels[i].Length);
            stored[i].CopyTo(output, offsets[i]);
        }

        return output;
    }

    private static byte[] CompressZlib(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(input, 0, input.Length);
        return ms.ToArray();
    }

    private static byte[] InflateZlibExact(ReadOnlySpan<byte> compressed, int expectedLength, int levelIndex)
    {
        if (compressed.IsEmpty || (long)compressed.Length * MaxDeflateExpansionRatio < expectedLength)
            throw new InvalidDataException($"KTX2 ZLIB mip level {levelIndex} compressed size {compressed.Length} cannot expand to {expectedLength} bytes.");
        using var src = new MemoryStream(compressed.ToArray(), writable: false);
        using var zlib = new ZLibStream(src, CompressionMode.Decompress);
        var output = new byte[expectedLength];
        var readTotal = 0;
        while (readTotal < expectedLength)
        {
            var n = zlib.Read(output, readTotal, expectedLength - readTotal);
            if (n == 0)
                throw new InvalidDataException($"KTX2 ZLIB mip level {levelIndex} ended early ({readTotal} of {expectedLength} bytes).");
            readTotal += n;
        }
        if (zlib.ReadByte() != -1)
            throw new InvalidDataException($"KTX2 ZLIB mip level {levelIndex} produced more than {expectedLength} bytes.");
        return output;
    }
}
