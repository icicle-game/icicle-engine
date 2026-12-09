using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Icicle.Importers;

/// <summary>
/// Pure managed OpenEXR 2.0 single-part scanline decoder supporting <c>NONE</c>, <c>RLE</c>, <c>ZIPS</c>, and <c>ZIP</c>
/// compression with <c>HALF</c> and <c>FLOAT</c> RGB/RGBA/Y channels. Fails closed on unsupported compression and
/// tiled, deep, or multi-part files.
/// </summary>
public static class ExrCodec
{
    private const uint Magic = 20000630u; // 0x76 0x2F 0x31 0x01 LE
    private const int MaxDimension = 16384;
    private const long MaxPixels = 64L * 1024L * 1024L;
    private const int MaxChannels = 64;
    private const long MaxBlockBytes = 64L * 1024L * 1024L;
    private const float MaxRadiance = 65504f;

    private const uint FlagTiled = 0x200u;
    private const uint FlagDeep = 0x800u;
    private const uint FlagMultiPart = 0x1000u;

    private const byte CompNone = 0;
    private const byte CompRle = 1;
    private const byte CompZips = 2;
    private const byte CompZip = 3;

    private const int PixelUint = 0;
    private const int PixelHalf = 1;
    private const int PixelFloat = 2;

    private readonly record struct ChannelDef(string Name, int PixelType, int BytesPerPixel, int ByteOffsetInLine);

    public static bool IsExr(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)) == Magic;

    public static DecodedHdrImage Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8)
            throw new InvalidDataException("OpenEXR payload is truncated before the 8-byte header.");
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4));
        if (magic != Magic)
            throw new InvalidDataException($"Invalid OpenEXR magic 0x{magic:X8}.");

        var versionField = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
        var version = versionField & 0xFFu;
        if (version != 2u)
            throw new InvalidDataException($"Unsupported OpenEXR format version {version}; expected 2.");
        if ((versionField & FlagTiled) != 0u)
            throw new InvalidDataException("Tiled OpenEXR images are not supported; expected a single-part scanline image.");
        if ((versionField & FlagDeep) != 0u)
            throw new InvalidDataException("Deep OpenEXR images are not supported; expected a flat scanline image.");
        if ((versionField & FlagMultiPart) != 0u)
            throw new InvalidDataException("Multi-part OpenEXR images are not supported; expected a single-part scanline image.");

        var pos = 8;
        List<ChannelDef>? channels = null;
        byte? compression = null;
        (int XMin, int YMin, int XMax, int YMax)? dataWindow = null;
        var headerClosed = false;

        while (pos < bytes.Length)
        {
            if (bytes[pos] == 0)
            {
                pos++;
                headerClosed = true;
                break;
            }
            var attrName = ReadNullTerminatedAscii(bytes, ref pos);
            var attrType = ReadNullTerminatedAscii(bytes, ref pos);
            if (pos + 4 > bytes.Length)
                throw new InvalidDataException($"OpenEXR attribute \"{attrName}\" is truncated before size.");
            var attrSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
            pos += 4;
            if (attrSize < 0 || attrSize > bytes.Length - pos)
                throw new InvalidDataException($"OpenEXR attribute \"{attrName}\" ({attrSize} bytes) runs past the end of the file.");

            var attrData = bytes.Slice(pos, attrSize);
            pos += attrSize;

            if (attrName == "tiles")
                throw new InvalidDataException("Tiled OpenEXR images are not supported.");
            if (attrName == "channels" && attrType == "chlist")
                channels = ParseChannels(attrData);
            else if (attrName == "compression" && attrType == "compression")
            {
                if (attrData.Length != 1)
                    throw new InvalidDataException("OpenEXR compression attribute must be 1 byte.");
                compression = attrData[0];
            }
            else if (attrName == "dataWindow" && attrType == "box2i")
            {
                if (attrData.Length != 16)
                    throw new InvalidDataException("OpenEXR dataWindow attribute must be 16 bytes.");
                dataWindow = (
                    BinaryPrimitives.ReadInt32LittleEndian(attrData.Slice(0, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(attrData.Slice(4, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(attrData.Slice(8, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(attrData.Slice(12, 4)));
            }
        }

        if (!headerClosed)
            throw new InvalidDataException("OpenEXR header is truncated before terminating null byte.");
        if (channels is null || channels.Count == 0)
            throw new InvalidDataException("OpenEXR header is missing channels attribute.");
        if (channels.Count > MaxChannels)
            throw new InvalidDataException($"OpenEXR channel count ({channels.Count}) exceeds maximum of {MaxChannels}.");
        if (compression is null)
            throw new InvalidDataException("OpenEXR header is missing compression attribute.");
        if (dataWindow is null)
            throw new InvalidDataException("OpenEXR header is missing dataWindow attribute.");

        var comp = compression.Value;
        ValidateCompression(comp);

        var (xMin, yMin, xMax, yMax) = dataWindow.Value;
        long widthLong = (long)xMax - xMin + 1L;
        long heightLong = (long)yMax - yMin + 1L;
        if (widthLong <= 0 || heightLong <= 0 || widthLong > MaxDimension || heightLong > MaxDimension ||
            widthLong * heightLong > MaxPixels)
        {
            throw new InvalidDataException($"Invalid OpenEXR dataWindow [{xMin},{yMin}]..[{xMax},{yMax}].");
        }
        var width = (int)widthLong;
        var height = (int)heightLong;

        // Resolve channel offsets within one scanline (chlist order).
        long lineBytesLong = 0;
        var resolvedChannels = new ChannelDef[channels.Count];
        int rIdx = -1, gIdx = -1, bIdx = -1, yIdx = -1;
        for (var i = 0; i < channels.Count; i++)
        {
            var ch = channels[i];
            if (lineBytesLong > MaxBlockBytes)
                throw new InvalidDataException($"OpenEXR scanline size ({lineBytesLong} bytes) exceeds maximum of {MaxBlockBytes} bytes.");
            resolvedChannels[i] = ch with { ByteOffsetInLine = (int)lineBytesLong };
            lineBytesLong += (long)width * ch.BytesPerPixel;
            switch (ch.Name)
            {
                case "R": rIdx = i; break;
                case "G": gIdx = i; break;
                case "B": bIdx = i; break;
                case "Y": yIdx = i; break;
            }
        }

        bool useRgb;
        if (rIdx >= 0 && gIdx >= 0 && bIdx >= 0)
        {
            useRgb = true;
            RequireFloatOrHalf(resolvedChannels[rIdx]);
            RequireFloatOrHalf(resolvedChannels[gIdx]);
            RequireFloatOrHalf(resolvedChannels[bIdx]);
        }
        else if (yIdx >= 0)
        {
            useRgb = false;
            RequireFloatOrHalf(resolvedChannels[yIdx]);
        }
        else
        {
            throw new InvalidDataException("OpenEXR image must contain RGB or Y luminance channels.");
        }

        var linesPerBlock = comp == CompZip ? 16 : 1;
        long maxBlockBytesLong = (long)linesPerBlock * lineBytesLong;
        if (lineBytesLong <= 0 || maxBlockBytesLong <= 0 || maxBlockBytesLong > MaxBlockBytes)
            throw new InvalidDataException($"OpenEXR block size ({maxBlockBytesLong} bytes) exceeds maximum of {MaxBlockBytes} bytes.");
        var lineBytes = (int)lineBytesLong;
        var maxBlockBytes = (int)maxBlockBytesLong;

        var chunkCount = (height + linesPerBlock - 1) / linesPerBlock;
        var dataStart = pos + (long)chunkCount * 8L;
        if (dataStart > bytes.Length)
            throw new InvalidDataException("OpenEXR scanline offset table is truncated.");
        if (comp == CompNone && (long)height * lineBytesLong > bytes.Length - dataStart)
            throw new InvalidDataException("Uncompressed OpenEXR payload is smaller than declared scanline data.");

        // Pre-scan every chunk header before allocating pixel or decompression scratch buffers.
        var offsets = new ulong[chunkCount];
        var seenChunk = new bool[chunkCount];
        var ranges = new (long Start, long End)[chunkCount];
        var rangesSorted = true;
        var prevEnd = dataStart;
        var maxZlibPacked = 0;

        for (var c = 0; c < chunkCount; c++)
        {
            var off = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + c * 8, 8));
            if (off < (ulong)dataStart || off > (ulong)bytes.Length || (long)off + 8L > bytes.Length)
                throw new InvalidDataException($"OpenEXR scanline block {c} offset {off} is out of bounds.");

            var bPos = (int)off;
            var yCoord = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(bPos, 4));
            var packedSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(bPos + 4, 4));
            bPos += 8;

            if (yCoord < yMin || yCoord > yMax)
                throw new InvalidDataException($"OpenEXR scanline block {c} has out-of-range y={yCoord}.");
            var relY = (int)((long)yCoord - yMin);
            if (relY % linesPerBlock != 0)
                throw new InvalidDataException($"OpenEXR scanline block {c} y={yCoord} is not aligned to block height {linesPerBlock}.");
            var chunkIdx = relY / linesPerBlock;
            if (seenChunk[chunkIdx])
                throw new InvalidDataException($"OpenEXR scanline block {c} duplicates y={yCoord}.");
            seenChunk[chunkIdx] = true;

            if (packedSize < 0 || packedSize > bytes.Length - bPos)
                throw new InvalidDataException($"OpenEXR scanline block {c} payload ({packedSize} bytes) runs past EOF.");

            var blockLines = Math.Min(linesPerBlock, height - relY);
            var unpackedSize = checked(blockLines * lineBytes);

            if (comp == CompNone)
            {
                if (packedSize != unpackedSize)
                    throw new InvalidDataException($"Uncompressed OpenEXR block {c} size {packedSize} does not match expected {unpackedSize}.");
            }
            else if (packedSize > unpackedSize)
            {
                throw new InvalidDataException($"OpenEXR block {c} packed size {packedSize} exceeds unpacked size {unpackedSize}.");
            }
            else if (packedSize != unpackedSize)
            {
                long maxRatio = comp == CompRle ? 128L : 1032L;
                if (packedSize == 0 || (long)packedSize * maxRatio < unpackedSize)
                    throw new InvalidDataException($"OpenEXR block {c} packed size {packedSize} cannot expand to {unpackedSize} bytes.");
                if (comp is CompZips or CompZip && packedSize > maxZlibPacked)
                    maxZlibPacked = packedSize;
            }

            var start = (long)off;
            var end = start + 8L + packedSize;
            if (start < prevEnd)
                rangesSorted = false;
            else
                prevEnd = end;
            offsets[c] = off;
            ranges[c] = (start, end);
        }

        if (!rangesSorted)
        {
            Array.Sort(ranges, static (a, b) => a.Start.CompareTo(b.Start));
            for (var i = 1; i < chunkCount; i++)
            {
                if (ranges[i].Start < ranges[i - 1].End)
                    throw new InvalidDataException("OpenEXR scanline chunks overlap or share an offset.");
            }
        }

        var rgb = new float[checked(width * height * 3)];
        var unpackScratch = comp == CompNone ? [] : new byte[maxBlockBytes];
        var filterScratch = comp == CompNone ? [] : new byte[maxBlockBytes];
        var packedScratch = maxZlibPacked > 0 ? new byte[maxZlibPacked] : [];

        for (var c = 0; c < chunkCount; c++)
        {
            var bPos = (int)offsets[c];
            var yCoord = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(bPos, 4));
            var packedSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(bPos + 4, 4));
            bPos += 8;

            var blockLines = Math.Min(linesPerBlock, (int)((long)yMax - yCoord + 1L));
            var unpackedSize = checked(blockLines * lineBytes);
            var packed = bytes.Slice(bPos, packedSize);
            ReadOnlySpan<byte> rawBlock;

            if (comp == CompNone || packedSize == unpackedSize)
            {
                // Uncompressed mode or OpenEXR verbatim fallback for incompressible blocks.
                rawBlock = packed;
            }
            else
            {
                var tmp = filterScratch.AsSpan(0, unpackedSize);
                if (comp == CompRle)
                    DecompressRle(packed, tmp);
                else
                    DecompressZlib(packed, packedScratch, tmp);

                var dst = unpackScratch.AsSpan(0, unpackedSize);
                UndoPredictorAndDeinterleave(tmp, dst);
                rawBlock = dst;
            }

            for (var dy = 0; dy < blockLines; dy++)
            {
                var row = (yCoord + dy) - yMin;
                var lineSpan = rawBlock.Slice(dy * lineBytes, lineBytes);
                var rowOut = row * width * 3;
                if (useRgb)
                {
                    var chR = resolvedChannels[rIdx];
                    var chG = resolvedChannels[gIdx];
                    var chB = resolvedChannels[bIdx];
                    var spanR = lineSpan.Slice(chR.ByteOffsetInLine, width * chR.BytesPerPixel);
                    var spanG = lineSpan.Slice(chG.ByteOffsetInLine, width * chG.BytesPerPixel);
                    var spanB = lineSpan.Slice(chB.ByteOffsetInLine, width * chB.BytesPerPixel);
                    for (var x = 0; x < width; x++)
                    {
                        var o = rowOut + x * 3;
                        rgb[o] = Sanitize(ReadPixel(spanR, x, chR.PixelType));
                        rgb[o + 1] = Sanitize(ReadPixel(spanG, x, chG.PixelType));
                        rgb[o + 2] = Sanitize(ReadPixel(spanB, x, chB.PixelType));
                    }
                }
                else
                {
                    var chY = resolvedChannels[yIdx];
                    var spanY = lineSpan.Slice(chY.ByteOffsetInLine, width * chY.BytesPerPixel);
                    for (var x = 0; x < width; x++)
                    {
                        var v = Sanitize(ReadPixel(spanY, x, chY.PixelType));
                        var o = rowOut + x * 3;
                        rgb[o] = v;
                        rgb[o + 1] = v;
                        rgb[o + 2] = v;
                    }
                }
            }
        }

        return new DecodedHdrImage(width, height, rgb);
    }

    private static void ValidateCompression(byte comp)
    {
        switch (comp)
        {
            case CompNone:
            case CompRle:
            case CompZips:
            case CompZip:
                return;
            case 4: throw new InvalidDataException("OpenEXR PIZ compression is not supported; re-export as NONE, RLE, ZIPS, or ZIP.");
            case 5: throw new InvalidDataException("OpenEXR PXR24 compression is not supported; re-export as NONE, RLE, ZIPS, or ZIP.");
            case 6: throw new InvalidDataException("OpenEXR B44 compression is not supported; re-export as NONE, RLE, ZIPS, or ZIP.");
            case 7: throw new InvalidDataException("OpenEXR B44A compression is not supported; re-export as NONE, RLE, ZIPS, or ZIP.");
            case 8: throw new InvalidDataException("OpenEXR DWAA compression is not supported; re-export as NONE, RLE, ZIPS, or ZIP.");
            case 9: throw new InvalidDataException("OpenEXR DWAB compression is not supported; re-export as NONE, RLE, ZIPS, or ZIP.");
            default: throw new InvalidDataException($"Unknown OpenEXR compression mode {comp}.");
        }
    }

    private static List<ChannelDef> ParseChannels(ReadOnlySpan<byte> data)
    {
        var list = new List<ChannelDef>();
        var pos = 0;
        while (pos < data.Length)
        {
            if (data[pos] == 0)
                return list;
            var name = ReadNullTerminatedAscii(data, ref pos);
            if (pos + 16 > data.Length)
                throw new InvalidDataException($"OpenEXR channel \"{name}\" descriptor is truncated.");
            var pixelType = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
            var xSampling = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 8, 4));
            var ySampling = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos + 12, 4));
            pos += 16;
            if (xSampling != 1 || ySampling != 1)
                throw new InvalidDataException($"Subsampled OpenEXR channel \"{name}\" ({xSampling}x{ySampling}) is not supported.");
            var bpp = pixelType switch
            {
                PixelUint => 4,
                PixelHalf => 2,
                PixelFloat => 4,
                _ => throw new InvalidDataException($"Unknown OpenEXR pixel type {pixelType} on channel \"{name}\"."),
            };
            if (list.Count >= MaxChannels)
                throw new InvalidDataException($"OpenEXR channel count exceeds maximum of {MaxChannels}.");
            list.Add(new ChannelDef(name, pixelType, bpp, 0));
        }
        throw new InvalidDataException("OpenEXR chlist attribute is missing terminating null byte.");
    }

    private static void RequireFloatOrHalf(ChannelDef ch)
    {
        if (ch.PixelType is not (PixelHalf or PixelFloat))
            throw new InvalidDataException($"OpenEXR color channel \"{ch.Name}\" must be HALF or FLOAT (got pixel type {ch.PixelType}).");
    }

    private static void DecompressRle(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        var inPos = 0;
        var outPos = 0;
        while (inPos < src.Length)
        {
            var count = unchecked((sbyte)src[inPos++]);
            if (count < 0)
            {
                var n = -count;
                if (inPos + n > src.Length || outPos + n > dst.Length)
                    throw new InvalidDataException("OpenEXR RLE literal run overruns buffer.");
                src.Slice(inPos, n).CopyTo(dst.Slice(outPos, n));
                inPos += n;
                outPos += n;
            }
            else
            {
                var n = count + 1;
                if (inPos >= src.Length || outPos + n > dst.Length)
                    throw new InvalidDataException("OpenEXR RLE repeat run overruns buffer.");
                var val = src[inPos++];
                dst.Slice(outPos, n).Fill(val);
                outPos += n;
            }
        }
        if (outPos != dst.Length)
            throw new InvalidDataException($"OpenEXR RLE decoded {outPos} bytes; expected {dst.Length}.");
    }

    private static void DecompressZlib(ReadOnlySpan<byte> src, byte[] packedScratch, Span<byte> dst)
    {
        src.CopyTo(packedScratch);
        using var ms = new MemoryStream(packedScratch, 0, src.Length, writable: false);
        using var zs = new ZLibStream(ms, CompressionMode.Decompress);
        var total = 0;
        while (total < dst.Length)
        {
            var read = zs.Read(dst.Slice(total));
            if (read == 0) break;
            total += read;
        }
        if (total != dst.Length)
            throw new InvalidDataException($"OpenEXR ZIP/ZIPS decoded {total} bytes; expected {dst.Length}.");
        if (zs.ReadByte() != -1)
            throw new InvalidDataException($"OpenEXR ZIP/ZIPS produced more than {dst.Length} bytes.");
    }

    private static void UndoPredictorAndDeinterleave(Span<byte> filtered, Span<byte> dst)
    {
        var n = filtered.Length;
        for (var i = 1; i < n; i++)
            filtered[i] = unchecked((byte)(filtered[i - 1] + filtered[i] - 128));

        var half = (n + 1) / 2;
        var t1 = 0;
        var t2 = half;
        var s = 0;
        while (s < n)
        {
            dst[s++] = filtered[t1++];
            if (s < n) dst[s++] = filtered[t2++];
        }
    }

    private static float ReadPixel(ReadOnlySpan<byte> channelSpan, int x, int pixelType) =>
        pixelType == PixelHalf
            ? (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(channelSpan.Slice(x * 2, 2)))
            : BinaryPrimitives.ReadSingleLittleEndian(channelSpan.Slice(x * 4, 4));

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> bytes, ref int pos)
    {
        var start = pos;
        while (pos < bytes.Length && bytes[pos] != 0)
        {
            if (pos - start > 512)
                throw new InvalidDataException("OpenEXR header string exceeds maximum length.");
            pos++;
        }
        if (pos >= bytes.Length)
            throw new InvalidDataException("OpenEXR header string is truncated before null terminator.");
        var str = Encoding.ASCII.GetString(bytes.Slice(start, pos - start));
        pos++;
        return str;
    }

    private static float Sanitize(float v) =>
        float.IsFinite(v) ? Math.Clamp(v, 0f, MaxRadiance) : 0f;
}
