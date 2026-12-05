using System.Buffers.Binary;
using System.Text;
using Icicle.Core;
using Xunit;

namespace Icicle.Core.Tests;

public sealed class ContentPackTests
{
    private const long TsBase = 1_796_507_438_000L; // > uint.MaxValue (UTC Unix ms)
    private const long TsMid = 4_102_444_800_000L;  // year 2100 UTC Unix ms
    private const long TsHigh64 = long.MaxValue - 1; // 9_223_372_036_854_775_806 (> 2^53)

    [Fact]
    public void BuildTimestampParseIsStrictFullInt64()
    {
        Assert.True(ContentPack.TryParseBuildTimestamp("1", out var t1));
        Assert.Equal(1L, t1);
        Assert.True(ContentPack.TryParseBuildTimestamp("1796507438123", out var tMs));
        Assert.Equal(1_796_507_438_123L, tMs);
        Assert.True(ContentPack.TryParseBuildTimestamp("9223372036854775807", out var tMax));
        Assert.Equal(long.MaxValue, tMax);
        Assert.True(ContentPack.CurrentBuildTimestamp() > 1_700_000_000_000L);

        Assert.False(ContentPack.TryParseBuildTimestamp("0", out _));
        Assert.False(ContentPack.TryParseBuildTimestamp("-1", out _));
        Assert.False(ContentPack.TryParseBuildTimestamp("+100", out _));
        Assert.False(ContentPack.TryParseBuildTimestamp(" 100", out _));
        Assert.False(ContentPack.TryParseBuildTimestamp("100.0", out _));
        Assert.False(ContentPack.TryParseBuildTimestamp("1.0.0", out _));
        Assert.False(ContentPack.TryParseBuildTimestamp("9223372036854775808", out _)); // Int64 overflow
        Assert.False(ContentPack.TryParseBuildTimestamp("", out _));
        Assert.Throws<FormatException>(() => ContentPack.ParseBuildTimestamp("0"));
    }

    [Fact]
    public async Task WriteAndReadRoundTripsDeduplicatedEntriesAndFull64BitTimestampDeterministically()
    {
        var shared = "same-texture-bytes"u8.ToArray();
        var req = new ContentPackWriteRequest
        {
            BuildTimestamp = TsHigh64,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/a.txt"] = shared,
                ["Assets/b.txt"] = shared,
                ["Assets/empty.txt"] = [],
            },
            Ids = new Dictionary<string, string>
            {
                ["Assets/a.txt"] = "id00000001",
                ["Assets/b.txt"] = "id00000002",
            },
            Chunks = new Dictionary<string, byte[]>
            {
                ["Assets/mesh.bin#c0"] = [1, 2, 3, 4],
            },
            Assemblies = new Dictionary<string, byte[]>
            {
                ["Demo.Game.dll"] = [0x4d, 0x5a, 0x90, 0x00],
            },
            GameEntry = new ContentGameEntry("Demo.Game.dll", "Demo.Game", "CreatePlugin"),
            MinEngineVersion = "1.3.0",
            MaxEngineVersion = "1.9.0",
        };

        using var ms1 = new MemoryStream();
        using var ms2 = new MemoryStream();
        var (h1, toc1) = await ContentPack.WriteAsync(ms1, req);
        var (h2, _) = await ContentPack.WriteAsync(ms2, req);

        // 64-byte aligned header preserves exact 64-bit timestamp (> 2^53) deterministically.
        Assert.Equal(64, ContentPack.HeaderSize);
        Assert.Equal(64, h1.RawBytes.Length);
        Assert.Equal(TsHigh64, h1.BuildTimestamp);
        Assert.Equal(TsHigh64, BinaryPrimitives.ReadInt64LittleEndian(h1.RawBytes.AsSpan(8, 8)));
        Assert.Equal(ms1.ToArray(), ms2.ToArray());
        Assert.Equal(h1.HeaderSha256Hex, h2.HeaderSha256Hex);
        // 4 unique blobs: shared (a+b deduped), empty, chunk, dll.
        Assert.Equal(4, toc1.Entries.Count);
        Assert.Equal(toc1.Assets["Assets/a.txt"], toc1.Assets["Assets/b.txt"]);

        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var sig = PatchSignature.Sign(h1.RawBytes, privPem);

        var layer = ContentPack.ParseFromMemory(ms1.ToArray(), sig, pubPem, engineVersion: "1.3.0");
        Assert.Equal(TsHigh64, layer.Toc.BuildTimestamp);
        var src = new LayeredPackAssetSource("icicle.content", "Assets/", [layer]);
        Assert.Equal(TsHigh64, src.HighestBuildTimestamp);
        Assert.Equal("same-texture-bytes", Encoding.UTF8.GetString(await src.ReadAsync("a.txt")));
        Assert.Equal("same-texture-bytes", Encoding.UTF8.GetString(await src.ReadAsync("b.txt")));
        Assert.Empty(await src.ReadAsync("empty.txt"));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await src.ReadChunkAsync("mesh.bin#c0"));

        // Non-positive timestamp rejected on write and TOC parse (including string/float JSON).
        using var badStream = new MemoryStream();
        await Assert.ThrowsAsync<FormatException>(() => ContentPack.WriteAsync(badStream, req with { BuildTimestamp = 0 }));
        await Assert.ThrowsAsync<FormatException>(() => ContentPack.WriteAsync(badStream, req with { BuildTimestamp = -5 }));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@1","buildTimestamp":"123","entries":{},"assets":{},"ids":{}}"""));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@1","buildTimestamp":123.5,"entries":{},"assets":{},"ids":{}}"""));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@1","buildTimestamp":0,"entries":{},"assets":{},"ids":{}}"""));

        // Tampering signature, header timestamp, flags, TOC byte, or payload byte fails closed.
        var (_, wrongPub) = PatchSignature.GenerateKeyPairPem();
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(ms1.ToArray(), sig, wrongPub, "1.3.0"));
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(ms1.ToArray(), null, pubPem, "1.3.0"));
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(ms1.ToArray(), sig, pubPem, "2.0.0"));

        var badHeaderTs = ms1.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(badHeaderTs.AsSpan(8, 8), TsHigh64 + 1);
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(badHeaderTs));

        var zeroHeaderTs = ms1.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(zeroHeaderTs.AsSpan(8, 8), 0L);
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(zeroHeaderTs));

        var badFlags = ms1.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badFlags.AsSpan(28, 4), 1u);
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(badFlags));

        var badToc = ms1.ToArray();
        badToc[^2] ^= 0x01;
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(badToc));

        var badPayload = ms1.ToArray();
        var aSlice = toc1.Entries[toc1.Assets["Assets/a.txt"]];
        badPayload[aSlice.Offset] ^= 0xFF;
        var tamperedLayer = ContentPack.ParseFromMemory(badPayload);
        var tamperedSrc = new LayeredPackAssetSource("icicle.content", "Assets/", [tamperedLayer]);
        await Assert.ThrowsAsync<InvalidDataException>(() => tamperedSrc.ReadAsync("a.txt"));
    }

    [Fact]
    public async Task LayeredPackAssetSourceOverridesOlderTimestampsHonorsTombstonesAndRejectsDuplicates()
    {
        static async Task<ContentPackLayer> MakePack(ContentPackWriteRequest req)
        {
            using var ms = new MemoryStream();
            await ContentPack.WriteAsync(ms, req);
            return ContentPack.ParseFromMemory(ms.ToArray());
        }

        var p1 = await MakePack(new ContentPackWriteRequest
        {
            BuildTimestamp = TsBase,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/keep.txt"] = "v1-keep"u8.ToArray(),
                ["Assets/mod.txt"] = "v1-mod"u8.ToArray(),
                ["Assets/del.txt"] = "v1-del"u8.ToArray(),
                ["Assets/readd.txt"] = "v1-readd"u8.ToArray(),
            },
            Ids = new Dictionary<string, string>
            {
                ["Assets/keep.txt"] = "idkeep0001",
                ["Assets/mod.txt"] = "idmod00001",
                ["Assets/del.txt"] = "iddel00001",
            },
            Assemblies = new Dictionary<string, byte[]>
            {
                ["Game.dll"] = [1, 0, 0],
                ["Old.dll"] = [9, 9, 9],
            },
            GameEntry = new ContentGameEntry("Game.dll", "Game", "CreatePlugin"),
        });

        var p2 = await MakePack(new ContentPackWriteRequest
        {
            BuildTimestamp = TsMid,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/mod.txt"] = "v2-mod"u8.ToArray(),
                ["Assets/new.txt"] = "v2-new"u8.ToArray(),
            },
            Ids = new Dictionary<string, string>
            {
                ["Assets/new.txt"] = "idnew00002",
            },
            Deleted = ["Assets/del.txt", "Assets/readd.txt", "Old.dll"],
        });

        // Distinct by +1 above 2^53 to verify exact Int64 comparison (no double rounding).
        var p3 = await MakePack(new ContentPackWriteRequest
        {
            BuildTimestamp = TsHigh64,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/mod.txt"] = "v3-mod"u8.ToArray(),
                ["Assets/readd.txt"] = "v3-readd"u8.ToArray(),
            },
            Assemblies = new Dictionary<string, byte[]>
            {
                ["Game.dll"] = [1, 0, 2],
            },
        });
        var p4 = await MakePack(new ContentPackWriteRequest
        {
            BuildTimestamp = long.MaxValue,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/mod.txt"] = "v4-max-int64"u8.ToArray(),
            },
        });

        // Deliberately pass unsorted order: highest 64-bit timestamp must still win.
        var src = new LayeredPackAssetSource("icicle.content", "Assets/", [p2, p4, p1, p3]);
        Assert.Equal(long.MaxValue, src.HighestBuildTimestamp);
        Assert.Equal("v1-keep", Encoding.UTF8.GetString(await src.ReadAsync("keep.txt")));
        Assert.Equal("v4-max-int64", Encoding.UTF8.GetString(await src.ReadAsync("mod.txt")));
        Assert.Equal("v2-new", Encoding.UTF8.GetString(await src.ReadAsync("new.txt")));
        Assert.Equal("v3-readd", Encoding.UTF8.GetString(await src.ReadAsync("readd.txt")));
        await Assert.ThrowsAsync<NotFoundError>(() => src.ReadAsync("del.txt"));

        Assert.Equal(["keep.txt", "mod.txt", "new.txt", "readd.txt"], await src.ListAsync());
        var ids = src.GetIds([]).OrderBy(static x => x.Path, StringComparer.Ordinal).ToArray();
        Assert.Equal([("keep.txt", "idkeep0001"), ("mod.txt", "idmod00001"), ("new.txt", "idnew00002")], ids);

        // MergeToManifest merges assemblies & tombstones consistently.
        var merged = ContentPackToc.MergeToManifest([p3.Toc, p1.Toc, p2.Toc]);
        Assert.Single(merged.Assemblies!);
        Assert.Equal(p3.Toc.Assemblies!["Game.dll"], merged.Assemblies!["Game.dll"].Sha256);
        Assert.False(merged.Assets.ContainsKey("Assets/del.txt"));
        Assert.Equal(p3.Toc.Assets["Assets/readd.txt"], merged.Assets["Assets/readd.txt"]);

        // Duplicate timestamps fail closed (no silent tie-breaking).
        var dup = await MakePack(new ContentPackWriteRequest
        {
            BuildTimestamp = TsMid,
            Assets = new Dictionary<string, byte[]>(),
        });
        Assert.Throws<InvalidDataException>(() => new LayeredPackAssetSource("icicle.content", "Assets/", [p1, p2, dup]));
        Assert.Throws<InvalidDataException>(() => ContentPackToc.MergeToManifest([p2.Toc, dup.Toc]));
    }

    [Fact]
    public void PackIndexManifestRoundTripsAndRejectsUnsafeFilenames()
    {
        var json = ContentPack.FormatPackIndex(["base-1796507438000.icpak", "patch-1796507439000.icpak"]);
        Assert.Equal(["base-1796507438000.icpak", "patch-1796507439000.icpak"], ContentPack.ParsePackIndex(json));

        Assert.Throws<FormatException>(() => ContentPack.ParsePackIndex("""{"format":"icicle.packIndex@1","packs":["../escape.icpak"]}"""));
        Assert.Throws<FormatException>(() => ContentPack.ParsePackIndex("""{"format":"icicle.packIndex@1","packs":["sub/a.icpak"]}"""));
        Assert.Throws<FormatException>(() => ContentPack.ParsePackIndex("""{"format":"icicle.packIndex@1","packs":["not-a-pack.bin"]}"""));
        Assert.Throws<FormatException>(() => ContentPack.ParsePackIndex("""{"format":"icicle.packIndex@1","packs":"bad"}"""));
        Assert.False(ContentPack.IsSafePackFileName("base-1.icpak\n"));
        var sha = new string('a', 64);
        Assert.Throws<FormatException>(() => ContentPackToc.Parse(
            $"{{\"format\":\"icicle.contentPack@1\",\"buildTimestamp\":1,\"entries\":{{\"{sha}\":{{\"offset\":9223372036854775800,\"length\":100}}}},\"assets\":{{}},\"ids\":{{}}}}"));
    }
}
