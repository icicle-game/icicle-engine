using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class DecoderAndParserSecurityTests
{
    private static byte[] BuildPng(uint width, uint height, byte bitDepth, byte colorType, byte[] idatPayload)
    {
        ReadOnlySpan<byte> sig = [0x89, (byte)'P', (byte)'N', (byte)'G', (byte)'\r', (byte)'\n', 0x1a, (byte)'\n'];
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = bitDepth;
        ihdr[9] = colorType;

        using var ms = new MemoryStream();
        ms.Write(sig);
        WriteChunk(ms, "IHDR"u8, ihdr);
        WriteChunk(ms, "IDAT"u8, idatPayload);
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();

        static void WriteChunk(MemoryStream target, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> lenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
            target.Write(lenBuf);
            target.Write(type);
            target.Write(data);
            byte[] crcInput = new byte[4 + data.Length];
            type.CopyTo(crcInput);
            data.CopyTo(crcInput.AsSpan(4));
            BinaryPrimitives.WriteUInt32BigEndian(lenBuf, PngCodec.ComputeCrc32(crcInput));
            target.Write(lenBuf);
        }
    }

    private static IRegistry BuildCoreRegistry()
    {
        var rb = new RegistryBuilder();
        rb.Add("icicle.test", ComponentDefinition.Kind, CoreComponents.Transform);
        rb.Add("icicle.test", ComponentDefinition.Kind, CoreComponents.GlobalTransform);
        return rb.Build();
    }

    [Fact]
    public void PngCodecRejectsDimensionsExceedingDefaultMaxPixelsBeforeInflate()
    {
        // 12500 x 8001 = 100_012_500 pixels (> 100_000_000 default budget), 1-bit grayscale
        // with 16 KiB fake zlib stream so ratio check passes if maxPixels is absent.
        var fakeZlib = new byte[16 * 1024];
        fakeZlib[0] = 0x78;
        fakeZlib[1] = 0x9c;
        var png = BuildPng(12_500, 8_001, bitDepth: 1, colorType: 0, fakeZlib);

        var ex = Assert.Throws<InvalidDataException>(() => PngCodec.DecodeRgba8(png));
        Assert.Contains("maxPixels", ex.Message, StringComparison.OrdinalIgnoreCase);

        var small = PngCodec.EncodeRgba8(4, 4, new byte[4 * 4 * 4]);
        Assert.Throws<InvalidDataException>(() => PngCodec.DecodeRgba8(small, maxPixels: 8));
        var decoded = PngCodec.DecodeRgba8(small, maxPixels: 16);
        Assert.Equal((4, 4), (decoded.Width, decoded.Height));
    }

    [Fact]
    public void PngCodecCapsZlibDecompressionAtExpectedScanlineSize()
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            // 1x1 RGBA8 expects 5 scanline bytes; feed 4 MiB of zeros (zip-bomb tail).
            var block = new byte[64 * 1024];
            block[1] = 42;
            zs.Write(block);
            block[1] = 0;
            for (var i = 1; i < 64; i++)
                zs.Write(block);
        }
        var png = BuildPng(1, 1, bitDepth: 8, colorType: 6, ms.ToArray());

        var before = GC.GetAllocatedBytesForCurrentThread();
        var (w, h, pixels) = PngCodec.DecodeRgba8(png);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal((1, 1), (w, h));
        Assert.Equal([42, 0, 0, 0], pixels);
        Assert.True(allocated < 512 * 1024, $"Expected capped decompression allocation < 512 KiB, got {allocated} bytes.");
    }

    [Fact]
    public void PngCodecAvoidsFullScanlinePreallocationOnTruncatedZlib()
    {
        // 8000 x 8000 (64M <= 100M) 1-bit grayscale => ~8 MB expected scanlines,
        // with a 16 KiB truncated zlib header that fails immediately.
        var badZlib = new byte[16 * 1024];
        badZlib[0] = 0x78;
        badZlib[1] = 0x9c;
        badZlib[2] = 0x03;
        badZlib[3] = 0x00;
        var png = BuildPng(8_000, 8_000, bitDepth: 1, colorType: 0, badZlib);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => PngCodec.DecodeRgba8(png));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1024 * 1024, $"Expected progressive allocation < 1 MiB on truncated stream, got {allocated} bytes.");
    }

    [Fact]
    public void TomlParserRejectsDeeplyNestedInlineArrays()
    {
        const int depth = 80;
        var toml = "a = " + new string('[', depth) + "1" + new string(']', depth);
        Assert.Throws<TomlSyntaxError>(() => TomlCodec.Parse(toml));
    }

    [Fact]
    public void TomlParserRejectsDeeplyNestedInlineTables()
    {
        const int depth = 80;
        var sb = new StringBuilder("a = ");
        for (var i = 0; i < depth; i++) sb.Append("{ x = ");
        sb.Append('1');
        for (var i = 0; i < depth; i++) sb.Append(" }");
        Assert.Throws<TomlSyntaxError>(() => TomlCodec.Parse(sb.ToString()));
    }

    [Fact]
    public void TomlParserAcceptsInlineArrayAtMaxDepth64()
    {
        const int depth = 64;
        var toml = "a = " + new string('[', depth) + "1" + new string(']', depth);
        var doc = TomlCodec.Parse(toml);
        Assert.NotNull(doc["a"]);
    }

    [Fact]
    public void TomlParserRejectsHighBitEightDigitUnicodeEscapeAsSyntaxError()
    {
        Assert.Throws<TomlSyntaxError>(() => TomlCodec.Parse("s = \"\\U80000000\""));
        Assert.Throws<TomlSyntaxError>(() => TomlCodec.Parse("s = \"\\UFFFFFFFF\""));
    }

    [Fact]
    public void TomlEmitterRejectsDeeplyNestedTablesAndInlineArrays()
    {
        var deepTable = new JsonObject();
        var curObj = deepTable;
        for (var i = 0; i < 80; i++)
        {
            var next = new JsonObject();
            curObj["n"] = next;
            curObj = next;
        }
        curObj["v"] = 1;
        Assert.Throws<FormatException>(() => TomlCodec.Emit(deepTable));

        var deepArr = new JsonArray();
        var curArr = deepArr;
        for (var i = 0; i < 80; i++)
        {
            var next = new JsonArray();
            curArr.Add((JsonNode?)next);
            curArr = next;
        }
        curArr.Add((JsonNode?)JsonValue.Create(1));
        Assert.Throws<FormatException>(() => TomlCodec.Emit(new JsonObject { ["a"] = deepArr }));
    }

    [Fact]
    public void JsonSchemaValidatorTimesOutOnCatastrophicBacktrackingRegex()
    {
        var schema = new JsonObject
        {
            ["type"] = "string",
            ["pattern"] = "^(a+)+$",
        };
        var input = JsonValue.Create(new string('a', 32) + "!");

        var sw = Stopwatch.StartNew();
        var mismatch = JsonSchemaValidator.Validate(input, schema, "field");
        sw.Stop();

        Assert.NotNull(mismatch);
        Assert.Contains("timed out", mismatch.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Expected < 1s timeout, took {sw.Elapsed}.");
    }

    [Fact]
    public void AnimationResolvePropertyPathRejectsIndexPlusWidthIntOverflow()
    {
        var reg = BuildCoreRegistry();
        var ex1 = Assert.Throws<FormatException>(() =>
            AnimationCodec.ResolvePropertyPath(reg, $"{CoreComponents.Transform.Id}.translation[2147483647]", 1, AnimationInterpolation.Linear));
        Assert.Contains("drives items", ex1.Message, StringComparison.Ordinal);

        var ex2 = Assert.Throws<FormatException>(() =>
            AnimationCodec.ResolvePropertyPath(reg, $"{CoreComponents.Transform.Id}.translation[999999999999]", 1, AnimationInterpolation.Linear));
        Assert.Contains("out of range", ex2.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WorldArchetypeRejectsChunkLayoutOffsetOverflow()
    {
        var reg = BuildCoreRegistry();
        // 1 << 29 is a positive power of two, and chunkRows * 8 overflows int32.
        using var world = new World(reg, new WorldOptions(ChunkRows: 1 << 29));
        Assert.Throws<OverflowException>(() => world.Spawn(CoreComponents.Transform.Init()));
    }

    [Fact]
    public void ChunkThrowsObjectDisposedExceptionAfterDispose()
    {
        var reg = BuildCoreRegistry();
        using var world = new World(reg, new WorldOptions(ChunkRows: 4));
        world.Spawn(CoreComponents.Transform.Init());
        var chunk = world.Archetypes.Single(a => a.Has(CoreComponents.Transform)).Chunks[0];

        chunk.Dispose();

        Assert.Throws<ObjectDisposedException>(() => { _ = chunk.Entities.Length; });
        Assert.Throws<ObjectDisposedException>(() => { _ = chunk.Ticks.Length; });
        Assert.Throws<ObjectDisposedException>(() => chunk.TryGetColumn(CoreComponents.Transform, out _));
        Assert.Throws<ObjectDisposedException>(() => chunk.GetColumn(0));
    }
}
