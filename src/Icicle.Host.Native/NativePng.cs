using System.Buffers.Binary;
using System.IO.Compression;

namespace Icicle.Host.Native;

/// <summary>8-bit RGBA image stored row by row from the top (<c>Width * Height * 4</c> bytes).</summary>
public sealed record RgbaImage(int Width, int Height, byte[] Data);

/// <summary>Pure C# 8-bit RGBA PNG encoder/decoder using <see cref="ZLibStream"/> and CRC-32.</summary>
public static class NativePng
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1u) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var c = 0xFFFFFFFFu;
        for (var i = 0; i < bytes.Length; i++)
            c = CrcTable[(c ^ bytes[i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    /// <summary>Encodes an 8-bit RGBA image into a PNG with unfiltered rows.</summary>
    public static byte[] Encode(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentOutOfRangeException.ThrowIfNegative(image.Width);
        ArgumentOutOfRangeException.ThrowIfNegative(image.Height);
        var stride = checked(image.Width * 4);
        var expected = checked(stride * image.Height);
        if (image.Data.Length < expected)
            throw new ArgumentException($"Expected at least {expected} RGBA bytes, got {image.Data.Length}.", nameof(image));

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)image.Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)image.Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;

        byte[] idat;
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                var rowBuf = new byte[stride + 1];
                rowBuf[0] = 0;
                for (var y = 0; y < image.Height; y++)
                {
                    image.Data.AsSpan(y * stride, stride).CopyTo(rowBuf.AsSpan(1));
                    zlib.Write(rowBuf, 0, rowBuf.Length);
                }
            }
            idat = compressed.ToArray();
        }

        using var output = new MemoryStream(Signature.Length + 25 + 12 + idat.Length + 12);
        output.Write(Signature);
        WriteChunk(output, "IHDR"u8, ihdr);
        WriteChunk(output, "IDAT"u8, idat);
        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    /// <summary>Decodes a non-interlaced 8-bit RGBA PNG.</summary>
    public static RgbaImage Decode(ReadOnlySpan<byte> png)
    {
        if (png.Length < Signature.Length || !png[..Signature.Length].SequenceEqual(Signature))
            throw new InvalidDataException("Not a PNG file.");

        var hasIhdr = false;
        var width = 0;
        var height = 0;
        using var idat = new MemoryStream();

        var at = Signature.Length;
        while (at + 12 <= png.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(at, 4));
            if ((ulong)at + 12UL + length > (ulong)png.Length)
                throw new InvalidDataException("Truncated PNG chunk.");

            var type = png.Slice(at + 4, 4);
            var body = png.Slice(at + 8, (int)length);
            var storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(at + 8 + (int)length, 4));
            var computedCrc = Crc32(png.Slice(at + 4, 4 + (int)length));
            if (storedCrc != computedCrc)
                throw new InvalidDataException("Corrupt PNG chunk CRC.");

            if (type.SequenceEqual("IHDR"u8))
            {
                if (body.Length != 13)
                    throw new InvalidDataException("Invalid PNG IHDR chunk length.");
                width = checked((int)BinaryPrimitives.ReadUInt32BigEndian(body[0..4]));
                height = checked((int)BinaryPrimitives.ReadUInt32BigEndian(body[4..8]));
                var depth = body[8];
                var color = body[9];
                var interlace = body[12];
                if (depth != 8 || color != 6 || interlace != 0)
                    throw new InvalidDataException("Only non-interlaced 8-bit RGBA PNGs can be read.");
                hasIhdr = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(body);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }

            at += 12 + (int)length;
        }

        if (!hasIhdr)
            throw new InvalidDataException("PNG is missing an IHDR chunk.");

        var stride = checked(width * 4);
        var expectedRowsLen = checked((stride + 1) * height);
        var rows = new byte[expectedRowsLen];
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
        {
            var read = zlib.ReadAtLeast(rows, expectedRowsLen, throwOnEndOfStream: false);
            if (read != expectedRowsLen)
                throw new InvalidDataException($"Truncated PNG image data: expected {expectedRowsLen} bytes, got {read}.");
        }

        var data = new byte[checked(stride * height)];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (stride + 1);
            var filter = rows[rowStart];
            var outStart = y * stride;
            for (var x = 0; x < stride; x++)
            {
                var a = x >= 4 ? data[outStart + x - 4] : 0;
                var b = y > 0 ? data[outStart + x - stride] : 0;
                var c = x >= 4 && y > 0 ? data[outStart + x - 4 - stride] : 0;
                var predictor = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) >> 1,
                    4 => Paeth(a, b, c),
                    _ => throw new InvalidDataException($"Row {y} has unknown PNG filter {filter}."),
                };
                data[outStart + x] = unchecked((byte)(rows[rowStart + 1 + x] + predictor));
            }
        }

        return new RgbaImage(width, height, data);
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)body.Length);
        output.Write(lenBuf);
        output.Write(type);
        output.Write(body);

        var c = 0xFFFFFFFFu;
        for (var i = 0; i < type.Length; i++)
            c = CrcTable[(c ^ type[i]) & 0xFF] ^ (c >> 8);
        for (var i = 0; i < body.Length; i++)
            c = CrcTable[(c ^ body[i]) & 0xFF] ^ (c >> 8);

        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, c ^ 0xFFFFFFFFu);
        output.Write(crcBuf);
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
