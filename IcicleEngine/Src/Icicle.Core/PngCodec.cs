using System.Buffers.Binary;
using System.IO.Compression;

namespace Icicle.Core;

/// <summary>Parsed PNG <c>IHDR</c> metadata.</summary>
public readonly record struct PngInfo(int Width, int Height, byte BitDepth, byte ColorType, byte Interlace)
{
    public int Channels => ColorType switch
    {
        0 => 1,
        2 => 3,
        3 => 1,
        4 => 2,
        6 => 4,
        _ => 0,
    };
}

/// <summary>Pure managed PNG decoder (all standard color types/depths and Adam7, to RGBA8) and RGBA8 PNG encoder.</summary>
public static class PngCodec
{
    public const long DefaultMaxPixels = 100_000_000;
    private const ulong MaxDeflateRatio = 1032;

    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', (byte)'\r', (byte)'\n', 0x1a, (byte)'\n'];
    private static ReadOnlySpan<byte> ChannelsOf => [1, 0, 3, 1, 2, 0, 4];

    private static readonly Pass[] WholePasses = [new(0, 0, 1, 1)];
    private static readonly Pass[] Adam7Passes =
    [
        new(0, 0, 8, 8), new(4, 0, 8, 8), new(0, 4, 4, 8), new(2, 0, 4, 4),
        new(0, 2, 2, 4), new(1, 0, 2, 2), new(0, 1, 1, 2),
    ];

    private static readonly uint[] CrcTable = BuildCrcTable();

    public static bool IsPng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && bytes[..8].SequenceEqual(Signature);

    /// <summary>Parses the <c>IHDR</c> chunk from PNG bytes, returning <see langword="false"/> if malformed or outside <paramref name="maxDimension"/>.</summary>
    public static bool TryReadInfo(ReadOnlySpan<byte> bytes, out PngInfo info, int maxDimension = int.MaxValue)
    {
        info = default;
        if (!IsPng(bytes) || bytes.Length < 33 ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4)) != 13 ||
            !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        uint width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        uint height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        if (width == 0 || height == 0 || width > (uint)maxDimension || height > (uint)maxDimension)
            return false;

        info = new PngInfo((int)width, (int)height, bytes[24], bytes[25], bytes[28]);
        return true;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xffffffffu;
        for (int i = 0; i < data.Length; i++)
            crc = CrcTable[(crc ^ data[i]) & 0xff] ^ (crc >> 8);
        return ~crc;
    }

    /// <summary>Decodes any standard PNG into tightly packed top-down RGBA8 bytes.</summary>
    public static (int Width, int Height, byte[] Pixels) DecodeRgba8(
        ReadOnlySpan<byte> bytes,
        bool verifyCrc = false,
        long maxPixels = DefaultMaxPixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPixels);
        if (!IsPng(bytes) || bytes.Length < 33 ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4)) != 13 ||
            !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            throw new InvalidDataException("it does not start with a PNG header");
        }

        if (verifyCrc &&
            BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(29, 4)) != ComputeCrc32(bytes.Slice(12, 17)))
        {
            throw new InvalidDataException("Corrupt PNG chunk CRC.");
        }

        uint width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        uint height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        byte depth = bytes[24];
        byte colorType = bytes[25];
        byte channels = colorType < 7 ? ChannelsOf[colorType] : (byte)0;
        if (channels == 0)
            throw new InvalidDataException($"it has the unknown PNG color type {colorType}");

        bool packed = depth is 1 or 2 or 4;
        if (!(depth == 8 || (depth == 16 && colorType != 3) || (packed && colorType is 0 or 3)))
            throw new InvalidDataException($"it has {depth} bits per sample, which its PNG color type cannot have");

        if (bytes[26] != 0)
            throw new InvalidDataException($"it has the unknown PNG compression method {bytes[26]}");
        if (bytes[27] != 0)
            throw new InvalidDataException($"it has the unknown PNG filter method {bytes[27]}");
        byte interlace = bytes[28];
        if (interlace > 1)
            throw new InvalidDataException($"it has the unknown PNG interlace method {interlace}");
        if (width == 0 || height == 0 || width > 0x7fffffff || height > 0x7fffffff)
            throw new InvalidDataException("its PNG header has no valid size");
        if ((long)width * height > maxPixels)
            throw new InvalidDataException($"PNG dimensions {width}x{height} exceed maxPixels budget ({maxPixels}).");

        ulong compressed = 0;
        int end = 0;
        uint colors = 0;
        uint alphas = 0;
        Span<byte> palette = stackalloc byte[256 * 4];
        palette.Fill(255);
        bool keyed = false;
        Span<uint> key = stackalloc uint[3];

        int at = 33;
        while (end == 0)
        {
            if (bytes.Length - at < 12)
                throw new InvalidDataException("it ends before its IEND chunk");
            uint chunkSize = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(at, 4));
            if (chunkSize > (uint)(bytes.Length - at - 12))
                throw new InvalidDataException("it ends inside a chunk");

            int sizeInt = (int)chunkSize;
            if (verifyCrc &&
                BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(at + 8 + sizeInt, 4)) != ComputeCrc32(bytes.Slice(at + 4, 4 + sizeInt)))
            {
                throw new InvalidDataException("Corrupt PNG chunk CRC.");
            }

            ReadOnlySpan<byte> chunkType = bytes.Slice(at + 4, 4);
            ReadOnlySpan<byte> data = bytes.Slice(at + 8, sizeInt);

            if (chunkType.SequenceEqual("IDAT"u8))
            {
                compressed = checked(compressed + chunkSize);
            }
            else if (chunkType.SequenceEqual("IEND"u8))
            {
                end = at;
            }
            else if (chunkType.SequenceEqual("PLTE"u8) && colorType == 3)
            {
                if (chunkSize % 3 != 0)
                    throw new InvalidDataException($"its palette is {chunkSize} bytes long, not a multiple of 3");
                colors = Math.Min(chunkSize / 3, 256u);
                for (int i = 0; i < (int)colors; i++)
                {
                    palette[i * 4] = data[i * 3];
                    palette[i * 4 + 1] = data[i * 3 + 1];
                    palette[i * 4 + 2] = data[i * 3 + 2];
                    palette[i * 4 + 3] = 255;
                }
            }
            else if (chunkType.SequenceEqual("tRNS"u8) && colorType == 3 && compressed == 0 && alphas == 0)
            {
                alphas = chunkSize;
                if (alphas > colors)
                    throw new InvalidDataException($"its palette has alpha for {alphas} colors, more than it has");
                for (int i = 0; i < (int)alphas; i++)
                    palette[i * 4 + 3] = data[i];
            }
            else if (chunkType.SequenceEqual("tRNS"u8) && colorType is 0 or 2 &&
                     chunkSize == (uint)(channels * 2) && compressed == 0 && !keyed)
            {
                keyed = true;
                uint mask = (1u << depth) - 1u;
                for (int c = 0; c < channels; c++)
                    key[c] = (uint)((data[c * 2] << 8) | data[c * 2 + 1]) & mask;
            }

            at += 12 + sizeInt;
        }

        Pass[] passes = interlace != 0 ? Adam7Passes : WholePasses;
        ulong totalSize = 0;
        foreach (Pass pass in passes)
        {
            uint w = pass.Width(width);
            uint h = pass.Height(height);
            if ((ulong)w * depth * channels > 0x7ffffff8ul)
                throw new InvalidDataException("it has more pixels than can be decoded");
            if (w > 0)
            {
                ulong rowStride = (ulong)RowBytes(w, depth, channels) + 1ul;
                if (h > 0 && rowStride > (ulong.MaxValue - totalSize) / h)
                    throw new InvalidDataException("it has more pixels than can be decoded");
                totalSize += rowStride * h;
            }
        }

        // Deflate produces at most 258 bytes from 2 bits (1032x expansion).
        if (compressed <= ulong.MaxValue / MaxDeflateRatio && totalSize > compressed * MaxDeflateRatio)
            throw new InvalidDataException("its compressed pixels are fewer than its size");
        if (compressed > (ulong)Array.MaxLength || totalSize > (ulong)Array.MaxLength)
            throw new InvalidDataException("it needs more memory than there is");

        ulong pixelBytes = (ulong)width * height * 4ul;
        if (pixelBytes > (ulong)Array.MaxLength)
            throw new InvalidDataException("it needs more memory than there is");

        byte[] zlib = new byte[(int)compressed];
        int offset = 0;
        for (int pos = 33; pos < end;)
        {
            int chunkSize = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(pos, 4));
            if (bytes.Slice(pos + 4, 4).SequenceEqual("IDAT"u8))
            {
                bytes.Slice(pos + 8, chunkSize).CopyTo(zlib.AsSpan(offset, chunkSize));
                offset += chunkSize;
            }
            pos += 12 + chunkSize;
        }

        byte[] rows = Inflate(zlib, (int)totalSize);
        byte[] pixels = new byte[(int)pixelBytes];
        byte[] zeros = new byte[RowBytes(width, depth, channels)];
        byte[]? line = passes.Length > 1 ? new byte[width * 4] : null;
        int bpp = Math.Max(1, depth * channels / 8);

        int rowPos = 0;
        int imgWidth = (int)width;
        foreach (Pass pass in passes)
        {
            uint w = pass.Width(width);
            uint h = pass.Height(height);
            if (w == 0 || h == 0)
                continue;
            int rowBytes = RowBytes(w, depth, channels);
            ReadOnlySpan<byte> above = zeros.AsSpan(0, rowBytes);
            for (int y = 0; y < (int)h; y++)
            {
                byte filter = rows[rowPos++];
                Span<byte> row = rows.AsSpan(rowPos, rowBytes);
                Unfilter(row, above, bpp, filter);
                above = row;
                rowPos += rowBytes;

                int outRowOffset = (pass.Y + y * pass.StepY) * imgWidth * 4;
                if (passes.Length == 1)
                {
                    Expand(row, (int)w, colorType, depth, channels, palette, colors, keyed, key, pixels.AsSpan(outRowOffset, (int)w * 4));
                }
                else
                {
                    Span<byte> lineSpan = line!.AsSpan(0, (int)w * 4);
                    Expand(row, (int)w, colorType, depth, channels, palette, colors, keyed, key, lineSpan);
                    for (int x = 0; x < (int)w; x++)
                    {
                        int dst = outRowOffset + (pass.X + x * pass.StepX) * 4;
                        lineSpan.Slice(x * 4, 4).CopyTo(pixels.AsSpan(dst, 4));
                    }
                }
            }
        }

        return (imgWidth, (int)height, pixels);
    }

    /// <summary>Encodes tightly packed top-down 8-bit RGBA pixels as a standard PNG without copying the full RGBA buffer.</summary>
    public static byte[] EncodeRgba8(
        int width,
        int height,
        ReadOnlySpan<byte> rgba,
        CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        long expected = (long)width * height * 4L;
        if (rgba.Length != expected)
            throw new ArgumentException($"Expected {expected} RGBA8 bytes for {width}x{height}, got {rgba.Length}.", nameof(rgba));

        int stride = width * 4;
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, compressionLevel, leaveOpen: true))
        {
            for (int y = 0; y < height; y++)
            {
                zs.WriteByte(0);
                zs.Write(rgba.Slice(y * stride, stride));
            }
        }

        ReadOnlySpan<byte> compressed = ms.TryGetBuffer(out var seg) ? seg.AsSpan() : ms.ToArray();

        // Signature (8) + IHDR (25) + IDAT (12 + compressed) + IEND (12).
        byte[] output = new byte[checked(8 + 25 + 12 + compressed.Length + 12)];
        Signature.CopyTo(output);
        int pos = 8;

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        pos = WriteChunk(output, pos, "IHDR"u8, ihdr);
        pos = WriteChunk(output, pos, "IDAT"u8, compressed);
        WriteChunk(output, pos, "IEND"u8, []);
        return output;
    }

    private static int RowBytes(uint pixels, int depth, int channels) =>
        (int)(((ulong)pixels * (uint)depth * (uint)channels + 7ul) / 8ul);

    private static byte[] Inflate(byte[] zlib, int size)
    {
        if (zlib.Length < 2 || (zlib[0] & 15) != 8 || (zlib[0] >> 4) > 7 ||
            ((zlib[0] << 8) | zlib[1]) % 31 != 0 || (zlib[1] & 32) != 0)
        {
            throw new InvalidDataException("its compressed pixels do not start as a zlib stream");
        }

        int initial = Math.Min(size, Math.Max(256, zlib.Length > int.MaxValue / 4 ? size : zlib.Length * 4));
        byte[] outBuffer = new byte[initial];
        try
        {
            using var input = new MemoryStream(zlib, writable: false);
            using var stream = new ZLibStream(input, CompressionMode.Decompress);
            int total = 0;
            while (total < size)
            {
                if (total == outBuffer.Length)
                    Array.Resize(ref outBuffer, (int)Math.Min((long)outBuffer.Length * 2L, size));
                int read = stream.Read(outBuffer, total, outBuffer.Length - total);
                if (read == 0)
                    break;
                total += read;
            }
            if (total < size)
                throw new InvalidDataException("its compressed pixels are fewer than its size");
        }
        catch (InvalidDataException ex) when (ex.Message == "its compressed pixels are fewer than its size")
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("its compressed pixels are damaged or cut off", ex);
        }

        return outBuffer;
    }

    private static void Unfilter(Span<byte> row, ReadOnlySpan<byte> above, int stride, byte filter)
    {
        int len = row.Length;
        switch (filter)
        {
            case 0:
                return;
            case 1:
                for (int i = stride; i < len; i++)
                    row[i] = unchecked((byte)(row[i] + row[i - stride]));
                return;
            case 2:
                for (int i = 0; i < len; i++)
                    row[i] = unchecked((byte)(row[i] + above[i]));
                return;
            case 3:
                int head = Math.Min(stride, len);
                for (int i = 0; i < head; i++)
                    row[i] = unchecked((byte)(row[i] + (above[i] >> 1)));
                for (int i = stride; i < len; i++)
                    row[i] = unchecked((byte)(row[i] + ((row[i - stride] + above[i]) >> 1)));
                return;
            case 4:
                Span<int> left = stackalloc int[stride];
                Span<int> corner = stackalloc int[stride];
                left.Clear();
                corner.Clear();
                for (int i = 0; i + stride <= len; i += stride)
                {
                    for (int k = 0; k < stride; k++)
                    {
                        int up = above[i + k];
                        int toLeft = Math.Abs(up - corner[k]);
                        int toUp = Math.Abs(left[k] - corner[k]);
                        int toCorner = Math.Abs(left[k] + up - 2 * corner[k]);
                        int best = toUp < toLeft ? up : left[k];
                        if (toCorner < (toUp < toLeft ? toUp : toLeft))
                            best = corner[k];
                        byte value = unchecked((byte)(row[i + k] + best));
                        row[i + k] = value;
                        left[k] = value;
                        corner[k] = up;
                    }
                }
                return;
            default:
                throw new InvalidDataException($"a row of its pixels has the unknown filter {filter}");
        }
    }

    private static uint Sample(ReadOnlySpan<byte> row, int x, int depth)
    {
        long bit = (long)x * depth;
        return (uint)((row[(int)(bit >> 3)] >> (8 - depth - (int)(bit & 7))) & ((1 << depth) - 1));
    }

    private static void Expand(
        ReadOnlySpan<byte> row,
        int count,
        byte colorType,
        byte depth,
        byte channels,
        ReadOnlySpan<byte> palette,
        uint colors,
        bool keyed,
        ReadOnlySpan<uint> key,
        Span<byte> output)
    {
        if (colorType == 3)
        {
            uint largest = 0;
            for (int x = 0; x < count; x++)
            {
                uint index = depth == 8 ? row[x] : Sample(row, x, depth);
                if (index > largest)
                    largest = index;
                int p = (int)index * 4;
                int o = x * 4;
                output[o] = palette[p];
                output[o + 1] = palette[p + 1];
                output[o + 2] = palette[p + 2];
                output[o + 3] = palette[p + 3];
            }
            if (largest >= colors)
                throw new InvalidDataException($"a pixel has the palette color {largest}, which its palette lacks");
            return;
        }

        if (colorType == 0 && depth < 8)
        {
            uint scale = 255u / ((1u << depth) - 1u);
            for (int x = 0; x < count; x++)
            {
                byte g = (byte)(Sample(row, x, depth) * scale);
                int o = x * 4;
                output[o] = g;
                output[o + 1] = g;
                output[o + 2] = g;
                output[o + 3] = 255;
            }
        }
        else if (colorType == 6 && depth == 8)
        {
            row[..(count * 4)].CopyTo(output);
            return;
        }
        else
        {
            // High byte of 16-bit samples matches the reference decoder.
            int step = depth >> 3;
            int pixelStride = channels * step;
            bool gray = channels < 3;
            bool opaque = (channels & 1) != 0;
            int alphaOffset = (channels - 1) * step;
            for (int x = 0, r = 0, o = 0; x < count; x++, r += pixelStride, o += 4)
            {
                output[o] = row[r];
                output[o + 1] = row[gray ? r : r + step];
                output[o + 2] = row[gray ? r : r + 2 * step];
                output[o + 3] = opaque ? (byte)255 : row[r + alphaOffset];
            }
        }

        if (!keyed)
            return;

        for (int x = 0; x < count; x++)
        {
            bool same = true;
            for (int c = 0; c < channels; c++)
            {
                int at = x * channels + c;
                uint value = depth == 16
                    ? (uint)((row[at * 2] << 8) | row[at * 2 + 1])
                    : depth == 8
                        ? row[at]
                        : Sample(row, x, depth);
                same &= value == key[c];
            }
            if (same)
                output[x * 4 + 3] = 0;
        }
    }

    private static int WriteChunk(Span<byte> target, int pos, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        BinaryPrimitives.WriteUInt32BigEndian(target.Slice(pos, 4), (uint)data.Length);
        type.CopyTo(target.Slice(pos + 4, 4));
        data.CopyTo(target.Slice(pos + 8, data.Length));
        uint crc = ComputeCrc32(target.Slice(pos + 4, 4 + data.Length));
        BinaryPrimitives.WriteUInt32BigEndian(target.Slice(pos + 8 + data.Length, 4), crc);
        return pos + 12 + data.Length;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private readonly record struct Pass(int X, int Y, int StepX, int StepY)
    {
        public uint Width(uint imageWidth) =>
            imageWidth > (uint)X ? (imageWidth - (uint)X + (uint)StepX - 1u) / (uint)StepX : 0u;

        public uint Height(uint imageHeight) =>
            imageHeight > (uint)Y ? (imageHeight - (uint)Y + (uint)StepY - 1u) / (uint)StepY : 0u;
    }
}
