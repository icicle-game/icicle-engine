using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Icicle.Core;
using Xunit;

namespace Icicle.Core.Tests;

public sealed class ContentPackTests
{
    [Fact]
    public void VersionParseIsStrictAndOrdered()
    {
        Assert.True(ContentPackVersion.TryParse("1.0.0", out var v100));
        Assert.True(ContentPackVersion.TryParse("1.2.10", out var v1210));
        Assert.True(ContentPackVersion.TryParse("2.0.0", out var v200));
        Assert.True(v100.CompareTo(v1210) < 0);
        Assert.True(v1210.CompareTo(v200) < 0);
        Assert.Equal("1.2.10", v1210.ToString());

        Assert.False(ContentPackVersion.TryParse("v1.0.0", out _));
        Assert.False(ContentPackVersion.TryParse("1.0", out _));
        Assert.False(ContentPackVersion.TryParse("1.0.0-alpha", out _));
        Assert.False(ContentPackVersion.TryParse(" 1.0.0", out _));
        Assert.False(ContentPackVersion.TryParse("-1.0.0", out _));
        Assert.False(ContentPackVersion.TryParse("", out _));
        Assert.Throws<FormatException>(() => ContentPackVersion.Parse("1.2"));
    }

    [Fact]
    public async Task WriteAndReadRoundTripsDeduplicatedEntriesDeterministically()
    {
        var shared = "same-texture-bytes"u8.ToArray();
        var req = new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 0),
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

        // Deterministic bit-exact output & intra-pack payload deduplication.
        Assert.Equal(ms1.ToArray(), ms2.ToArray());
        Assert.Equal(h1.HeaderSha256Hex, h2.HeaderSha256Hex);
        // 4 unique blobs: shared (a+b deduped), empty, chunk, dll.
        Assert.Equal(4, toc1.Entries.Count);
        Assert.Equal(toc1.Assets["Assets/a.txt"], toc1.Assets["Assets/b.txt"]);

        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var sig = PatchSignature.Sign(h1.RawBytes, privPem);

        var layer = ContentPack.ParseFromMemory(ms1.ToArray(), sig, pubPem, engineVersion: "1.3.0");
        Assert.Equal(new ContentPackVersion(1, 0, 0), layer.Toc.Version);
        var src = new LayeredPackAssetSource("icicle.content", "Assets/", [layer]);
        Assert.Equal("same-texture-bytes", Encoding.UTF8.GetString(await src.ReadAsync("a.txt")));
        Assert.Equal("same-texture-bytes", Encoding.UTF8.GetString(await src.ReadAsync("b.txt")));
        Assert.Empty(await src.ReadAsync("empty.txt"));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await src.ReadChunkAsync("mesh.bin#c0"));

        // Tampering signature, flags, TOC byte, or payload byte fails closed.
        var (_, wrongPub) = PatchSignature.GenerateKeyPairPem();
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(ms1.ToArray(), sig, wrongPub, "1.3.0"));
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(ms1.ToArray(), null, pubPem, "1.3.0"));
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(ms1.ToArray(), sig, pubPem, "2.0.0"));

        var badFlags = ms1.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badFlags.AsSpan(20, 4), 1u);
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
    public async Task LayeredPackAssetSourceOverridesOlderVersionsHonorsTombstonesAndRejectsDuplicates()
    {
        static async Task<ContentPackLayer> MakePack(ContentPackWriteRequest req)
        {
            using var ms = new MemoryStream();
            await ContentPack.WriteAsync(ms, req);
            return ContentPack.ParseFromMemory(ms.ToArray());
        }

        var p100 = await MakePack(new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 0),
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

        var p101 = await MakePack(new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 1),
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

        var p102 = await MakePack(new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 2),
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

        // Deliberately pass unsorted order: highest version must still win.
        var src = new LayeredPackAssetSource("icicle.content", "Assets/", [p101, p100, p102]);
        Assert.Equal("v1-keep", Encoding.UTF8.GetString(await src.ReadAsync("keep.txt")));
        Assert.Equal("v3-mod", Encoding.UTF8.GetString(await src.ReadAsync("mod.txt")));
        Assert.Equal("v2-new", Encoding.UTF8.GetString(await src.ReadAsync("new.txt")));
        Assert.Equal("v3-readd", Encoding.UTF8.GetString(await src.ReadAsync("readd.txt")));
        await Assert.ThrowsAsync<NotFoundError>(() => src.ReadAsync("del.txt"));

        Assert.Equal(["keep.txt", "mod.txt", "new.txt", "readd.txt"], await src.ListAsync());
        var ids = src.GetIds([]).OrderBy(static x => x.Path, StringComparer.Ordinal).ToArray();
        Assert.Equal([("keep.txt", "idkeep0001"), ("mod.txt", "idmod00001"), ("new.txt", "idnew00002")], ids);

        // MergeToManifest merges assemblies & tombstones consistently.
        var merged = ContentPackToc.MergeToManifest([p102.Toc, p100.Toc, p101.Toc]);
        Assert.Single(merged.Assemblies!);
        Assert.Equal(p102.Toc.Assemblies!["Game.dll"], merged.Assemblies!["Game.dll"].Sha256);
        Assert.False(merged.Assets.ContainsKey("Assets/del.txt"));
        Assert.Equal(p102.Toc.Assets["Assets/readd.txt"], merged.Assets["Assets/readd.txt"]);

        // Duplicate versions fail closed (no silent tie-breaking).
        var dup101 = await MakePack(new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 1),
            Assets = new Dictionary<string, byte[]>(),
        });
        Assert.Throws<InvalidDataException>(() => new LayeredPackAssetSource("icicle.content", "Assets/", [p100, p101, dup101]));
        Assert.Throws<InvalidDataException>(() => ContentPackToc.MergeToManifest([p101.Toc, dup101.Toc]));
    }

    [Fact]
    public void PackIndexManifestRoundTripsAndRejectsUnsafeFilenames()
    {
        var json = ContentPack.FormatPackIndex(["base-1.0.0.icpak", "patch-1.0.1.icpak"]);
        Assert.Equal(["base-1.0.0.icpak", "patch-1.0.1.icpak"], ContentPack.ParsePackIndex(json));

        Assert.Throws<FormatException>(() => ContentPack.ParsePackIndex("""{"format":"icicle.packIndex@1","packs":["../escape.icpak"]}"""));
        Assert.Throws<FormatException>(() => ContentPack.ParsePackIndex("""{"format":"icicle.packIndex@1","packs":["sub/a.icpak"]}"""));
        Assert.Throws<FormatException>(() => ContentPack.ParsePackIndex("""{"format":"icicle.packIndex@1","packs":["not-a-pack.bin"]}"""));
        Assert.Throws<FormatException>(() => ContentPack.ParsePackIndex("""{"format":"icicle.packIndex@1","packs":"bad"}"""));
    }
}
