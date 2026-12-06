using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Icicle.Importers.Tests;

internal static class TestHelpers
{
    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "IcicleEngine.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate IcicleEngine.slnx from test output directory.");
    }

    public static Func<uint> CreateRng(uint seed)
    {
        uint s = seed != 0 ? seed : 1u;
        return () =>
        {
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            return s;
        };
    }

    /// <summary>
    /// Checks digests of output the glTF importer bakes into project caches against rows of
    /// (<see cref="GltfImporter.Version"/>, digests), oldest first. Changed output needs a new row under a bumped
    /// importer version, since the cache key only changes with that version and existing projects keep stale meshes.
    /// </summary>
    public static void AssertBakedDigests(IReadOnlyList<(int ImporterVersion, string[] Digests)> history, params string[] actual)
    {
        for (int i = 1; i < history.Count; i++)
            Assert.True(history[i].ImporterVersion > history[i - 1].ImporterVersion, $"Digest rows must have increasing importer versions, but {history[i].ImporterVersion} follows {history[i - 1].ImporterVersion}.");
        var (version, expected) = history[^1];
        Assert.True(version <= GltfImporter.Version, $"The newest digest row is for glTF importer version {version}, but GltfImporter.Version is {GltfImporter.Version}.");
        Assert.True(expected.SequenceEqual(actual),
            $"Baked glTF output changed to [{string.Join(", ", actual)}] from the version {version} row [{string.Join(", ", expected)}]. " +
            "Existing projects keep their cached bakes until the importer version changes: bump GltfImporter.Version and add a row for it.");
    }

    public static string Sha256Prefix(params byte[][] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
            hash.AppendData(part);
        byte[] digest = hash.GetHashAndReset();
        return Convert.ToHexStringLower(digest.AsSpan(0, 8));
    }

    public static byte[] ZlibCompress(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zs.Write(data);
        }
        return ms.ToArray();
    }

    public static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static byte[] PngChunk(string type, ReadOnlySpan<byte> data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0, 4), (uint)data.Length);
        Encoding.ASCII.GetBytes(type, chunk.AsSpan(4, 4));
        data.CopyTo(chunk.AsSpan(8));
        return chunk;
    }

    public static byte[] PngHeader(int width, int height, int depth = 8, int colorType = 6, int interlace = 0)
    {
        var data = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4, 4), (uint)height);
        data[8] = (byte)depth;
        data[9] = (byte)colorType;
        data[10] = 0;
        data[11] = 0;
        data[12] = (byte)interlace;
        return PngChunk("IHDR", data);
    }

    public static byte[] BuildSyntheticPngRows(int width, int height, int depth, int colorType, int interlace, uint seed)
    {
        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => 1,
        };
        int bits = depth * channels;
        (int X, int Y, int Dx, int Dy)[] grid = interlace != 0
            ? [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
            : [(0, 0, 1, 1)];

        var passes = new List<(int Bytes, int Rows)>();
        int total = 0;
        foreach (var (x, y, dx, dy) in grid)
        {
            int w = width > x ? (width - x + dx - 1) / dx : 0;
            int h = height > y ? (height - y + dy - 1) / dy : 0;
            if (w > 0 && h > 0)
            {
                int rowBytes = (w * bits + 7) / 8;
                passes.Add((rowBytes, h));
                total += (rowBytes + 1) * h;
            }
        }

        var next = CreateRng(seed);
        var rows = new byte[total];
        int at = 0;
        int row = 0;
        byte value = 0;
        foreach (var (bytes, count) in passes)
        {
            for (int y = 0; y < count; y++)
            {
                rows[at++] = (byte)(row++ % 5);
                for (int x = 0; x < bytes; x++)
                {
                    if (x % 5 == 0)
                        value = (byte)(next() >> 13);
                    rows[at++] = value;
                }
            }
        }
        return rows;
    }

    public static byte[] BuildSyntheticPng(
        int width,
        int height,
        int depth = 8,
        int colorType = 6,
        int interlace = 0,
        byte[]? palette = null,
        byte[]? transparency = null,
        int chunks = 1,
        byte[]? rows = null,
        byte[]? compressedData = null,
        uint? seed = null)
    {
        uint effectiveSeed = seed ?? unchecked((uint)(width * 31 + height));
        byte[] data = compressedData ?? ZlibCompress(rows ?? BuildSyntheticPngRows(width, height, depth, colorType, interlace, effectiveSeed));
        int chunkSize = chunks > 0 ? (data.Length + chunks - 1) / chunks : data.Length;

        using var ms = new MemoryStream();
        ms.Write(PngSignature);
        ms.Write(PngHeader(width, height, depth, colorType, interlace));
        if (palette is not null)
            ms.Write(PngChunk("PLTE", palette));
        if (transparency is not null)
            ms.Write(PngChunk("tRNS", transparency));
        for (int i = 0; i < chunks; i++)
        {
            int start = Math.Min(i * chunkSize, data.Length);
            int len = Math.Min(chunkSize, data.Length - start);
            ms.Write(PngChunk("IDAT", data.AsSpan(start, len)));
        }
        ms.Write(PngChunk("IEND", []));
        return ms.ToArray();
    }

    public static byte[] BuildPalette(int entries)
    {
        var next = CreateRng((uint)entries);
        var pal = new byte[entries * 3];
        for (int i = 0; i < pal.Length; i++)
            pal[i] = (byte)(next() >> 24);
        return pal;
    }

    public static byte[] PatchFirst(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> find, int offset, ReadOnlySpan<byte> replacement)
    {
        var copy = bytes.ToArray();
        int idx = bytes.IndexOf(find);
        if (idx < 0)
            throw new InvalidOperationException("Pattern not found for patching.");
        replacement.CopyTo(copy.AsSpan(idx + offset));
        return copy;
    }

    public static byte[] ConcatBytes(params byte[][] parts)
    {
        int total = 0;
        foreach (var p in parts)
            total += p.Length;
        var outBytes = new byte[total];
        int at = 0;
        foreach (var p in parts)
        {
            p.CopyTo(outBytes, at);
            at += p.Length;
        }
        return outBytes;
    }
}
