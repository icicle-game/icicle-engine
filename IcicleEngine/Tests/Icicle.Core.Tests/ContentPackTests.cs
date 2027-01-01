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
        Assert.False(ContentPack.TryParseBuildTimestamp("9223372036854775808", out _));
        Assert.False(ContentPack.TryParseBuildTimestamp("", out _));
        Assert.Throws<FormatException>(() => ContentPack.ParseBuildTimestamp("0"));
    }

    [Fact]
    public void StreamingCrc32MatchesOneShotCrc32()
    {
        var data = Encoding.UTF8.GetBytes("icicle-content-pack-crc32-streaming-check-0123456789");
        var expected = PngCodec.ComputeCrc32(data);
        uint crc = 0xffffffffu;
        crc = PngCodec.UpdateCrc32(crc, data.AsSpan(0, 11));
        crc = PngCodec.UpdateCrc32(crc, data.AsSpan(11, 0));
        crc = PngCodec.UpdateCrc32(crc, data.AsSpan(11));
        Assert.Equal(expected, ~crc);
    }

    [Fact]
    public async Task WriteProducesFrontLoadedTocRelativeOffsetsAndValidCrc32()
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
        };

        // Sequential non-seekable write works because TOC lives at the front with 0-based payload offsets.
        using var ms1 = new MemoryStream();
        using var ms2 = new MemoryStream();
        var (h1, toc1) = await ContentPack.WriteAsync(ms1, req);
        _ = await ContentPack.WriteAsync(ms2, req);

        var raw1 = ms1.ToArray();
        Assert.Equal(40, ContentPack.HeaderSize);
        Assert.Equal("ICPAK\0\0\x02"u8.ToArray(), raw1[..8]);
        Assert.Equal(TsHigh64, h1.BuildTimestamp);
        Assert.Equal(TsHigh64, BinaryPrimitives.ReadInt64LittleEndian(raw1.AsSpan(8, 8)));
        Assert.Equal(ContentPack.HeaderSize + h1.TocLength, h1.PayloadOffset);
        Assert.Equal(h1.PayloadOffset + h1.PayloadLength, raw1.Length);
        Assert.Equal(raw1, ms2.ToArray());

        // TOC JSON sits immediately after the 40-byte fixed header and starts with '{'.
        Assert.Equal((byte)'{', raw1[ContentPack.HeaderSize]);
        Assert.Equal((byte)'}', raw1[h1.PayloadOffset - 1]);

        // 4 unique blobs: shared (a+b deduped), empty, chunk, dll; offsets are 0-based relative to PayloadOffset.
        Assert.Equal(4, toc1.Entries.Count);
        Assert.Equal(toc1.Assets["Assets/a.txt"], toc1.Assets["Assets/b.txt"]);
        Assert.Contains(toc1.Entries.Values, static s => s.Offset == 0);
        Assert.All(toc1.Entries.Values, s => Assert.True(s.Offset >= 0 && s.Offset + s.Length <= h1.PayloadLength));

        // Streaming whole-file CRC-32 passes on untouched archive.
        ms1.Position = 0;
        var verifiedHeader = await ContentPack.VerifyFileCrc32Async(ms1);
        Assert.Equal(h1.FileCrc32, verifiedHeader.FileCrc32);
        Assert.Equal(h1.HeaderCrc32, verifiedHeader.HeaderCrc32);

        var layer = ContentPack.ParseFromMemory(raw1);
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
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@3","buildTimestamp":"123","entries":{},"assets":{},"ids":{}}"""));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@3","buildTimestamp":123.5,"entries":{},"assets":{},"ids":{}}"""));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@3","buildTimestamp":0,"entries":{},"assets":{},"ids":{}}"""));

        // Legacy v1 magic fails closed.
        var v1Magic = (byte[])raw1.Clone();
        v1Magic[7] = 1;
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(v1Magic));

        // Corrupt header timestamp, flags, or front-loaded TOC byte fails HeaderCrc32 check.
        var badHeaderTs = (byte[])raw1.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(badHeaderTs.AsSpan(8, 8), TsHigh64 + 1);
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(badHeaderTs));

        var zeroHeaderTs = (byte[])raw1.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(zeroHeaderTs.AsSpan(8, 8), 0L);
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(zeroHeaderTs));

        var badFlags = (byte[])raw1.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badFlags.AsSpan(28, 4), 1u);
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(badFlags));

        var badToc = (byte[])raw1.Clone();
        badToc[ContentPack.HeaderSize + 5] ^= 0x01;
        Assert.Throws<InvalidDataException>(() => ContentPack.ParseFromMemory(badToc));

        // Corrupt payload byte leaves header mount fast, but whole-file CRC-32 fails closed.
        var badPayload = (byte[])raw1.Clone();
        badPayload[h1.PayloadOffset] ^= 0x80;
        using var badPayloadStream = new MemoryStream(badPayload);
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPack.VerifyFileCrc32Async(badPayloadStream));

        // Trailing garbage byte fails length / file CRC check.
        var trailing = new byte[raw1.Length + 1];
        raw1.CopyTo(trailing, 0);
        using var trailingStream = new MemoryStream(trailing);
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPack.VerifyFileCrc32Async(trailingStream));
    }

    [Fact]
    public async Task APatchBringsNewCodeToAGameForSeveralPlayersButNoOtherEngine()
    {
        async Task<string?> BuildOfAsync(string engine, params string[] codes)
        {
            var layers = new List<ContentPackLayer>();
            foreach (var code in codes)
            {
                using var file = new MemoryStream();
                var (header, _) = await ContentPack.WriteAsync(file, new ContentPackWriteRequest
                {
                    BuildTimestamp = TsBase + layers.Count,
                    Assets = new Dictionary<string, byte[]> { ["Assets/map.txt"] = [1] },
                    Release = layers.Count > 0 ? null : new([], engine, CodeInPacks: true, Fonts: false, ContentPackLookup.Folder),
                    Code = new string(code[0], 64),
                });
                layers.Add(new(ContentPack.VerifyAndParseToc(header, file.ToArray().AsSpan(ContentPack.HeaderSize, header.TocLength)), static (_, _) => throw new InvalidOperationException()));
            }
            return ContentPackIndex.Build(layers).GameBuild;
        }

        Assert.Equal(await BuildOfAsync("1.0", "b"), await BuildOfAsync("1.0", "a", "b"));
        Assert.NotEqual(await BuildOfAsync("2.0", "b"), await BuildOfAsync("1.0", "a", "b"));
    }

    [Fact]
    public async Task ContentPackIndexMergesHeadersWithoutReadingPayloadsAndOnlyReadsWinningSliceOnDemand()
    {
        var readCalls = new List<(long Timestamp, ContentPackSlice Slice)>();

        async Task<ContentPackLayer> MakeTrackedPack(ContentPackWriteRequest req)
        {
            using var ms = new MemoryStream();
            var (header, _) = await ContentPack.WriteAsync(ms, req);
            var raw = ms.ToArray();
            var toc = ContentPack.VerifyAndParseToc(header, raw.AsSpan(ContentPack.HeaderSize, header.TocLength));
            return new ContentPackLayer(toc, (slice, _) =>
            {
                readCalls.Add((toc.BuildTimestamp, slice));
                if (slice.Length == 0)
                    return Task.FromResult(Array.Empty<byte>());
                var start = checked((int)(header.PayloadOffset + slice.Offset));
                return Task.FromResult(raw.AsSpan(start, checked((int)slice.Length)).ToArray());
            });
        }

        var p1 = await MakeTrackedPack(new ContentPackWriteRequest
        {
            BuildTimestamp = TsBase,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/keep.txt"] = "v1-keep"u8.ToArray(),
                ["Assets/mod.txt"] = "v1-mod"u8.ToArray(),
                ["Assets/del.txt"] = "v1-del"u8.ToArray(),
                ["Assets/readd.txt"] = "v1-readd"u8.ToArray(),
                ["Assets/unused.txt"] = "never-read"u8.ToArray(),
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

        var p2 = await MakeTrackedPack(new ContentPackWriteRequest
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

        var p3 = await MakeTrackedPack(new ContentPackWriteRequest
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
        var p4 = await MakeTrackedPack(new ContentPackWriteRequest
        {
            BuildTimestamp = long.MaxValue,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/mod.txt"] = "v4-max-int64"u8.ToArray(),
            },
        });

        // Build unified merged mapping table from unsorted layers, create sources & host files, list files & scan IDs.
        var index = ContentPackIndex.Build([p2, p4, p1, p3]);
        var src = new LayeredPackAssetSource("icicle.content", "Assets/", index);
        var hostFiles = new ContentPackHostFiles(index);

        Assert.Equal([TsBase, TsMid, TsHigh64, long.MaxValue], index.BuildTimestamps);
        Assert.Equal(long.MaxValue, index.HighestBuildTimestamp);
        Assert.Equal(long.MaxValue, src.HighestBuildTimestamp);
        Assert.True(index.ContainsAsset("Assets/mod.txt"));
        Assert.False(index.ContainsAsset("Assets/del.txt"));
        Assert.Equal(["keep.txt", "mod.txt", "new.txt", "readd.txt", "unused.txt"], await src.ListAsync());
        Assert.Equal(["keep.txt", "mod.txt", "new.txt", "readd.txt", "unused.txt"], await hostFiles.ListAsync("Assets"));
        var ids = src.GetIds([]).OrderBy(static x => x.Path, StringComparer.Ordinal).ToArray();
        Assert.Equal([("keep.txt", "idkeep0001"), ("mod.txt", "idmod00001"), ("new.txt", "idnew00002")], ids);

        // ZERO payload bytes read before an asset is actually requested!
        Assert.Empty(readCalls);

        // Reading overridden asset hits ONLY the winning highest-timestamp pack (never p1/p2/p3).
        Assert.Equal("v4-max-int64", Encoding.UTF8.GetString(await src.ReadAsync("mod.txt")));
        Assert.Single(readCalls);
        Assert.Equal(long.MaxValue, readCalls[0].Timestamp);

        // ContentPackHostFiles uses the exact same merged mapping table on demand and rejects writes.
        Assert.Equal("v1-keep", Encoding.UTF8.GetString(await hostFiles.ReadAsync("Assets/keep.txt")));
        Assert.Equal("v2-new", Encoding.UTF8.GetString(await src.ReadAsync("new.txt")));
        Assert.Equal("v3-readd", Encoding.UTF8.GetString(await src.ReadAsync("readd.txt")));
        await Assert.ThrowsAsync<NotFoundError>(() => src.ReadAsync("del.txt"));
        await Assert.ThrowsAsync<NotFoundError>(() => hostFiles.ReadAsync("Assets/del.txt"));
        await Assert.ThrowsAsync<NotSupportedException>(() => hostFiles.WriteAsync("Assets/x.txt", new byte[1]));

        // Only the 4 explicitly requested assets triggered slice reads (unused.txt & overridden versions never read).
        Assert.Equal(4, readCalls.Count);

        // ReadAllAssembliesAsync reads only the winning assembly from p3 (never p1's old Game.dll or deleted Old.dll).
        readCalls.Clear();
        var asms = await index.ReadAllAssembliesAsync();
        Assert.Single(asms);
        Assert.Equal(new byte[] { 1, 0, 2 }, asms["Game.dll"]);
        Assert.Single(readCalls);
        Assert.Equal(TsHigh64, readCalls[0].Timestamp);

        // Duplicate timestamps fail closed.
        var dup = await MakeTrackedPack(new ContentPackWriteRequest
        {
            BuildTimestamp = TsMid,
            Assets = new Dictionary<string, byte[]>(),
        });
        Assert.Throws<InvalidDataException>(() => ContentPackIndex.Build([p1, p2, dup]));
        Assert.Same(index.MergedManifest, index.MergedManifest);
        Assert.Equal(3L, index.MergedManifest.Assemblies!["Game.dll"].Bytes);
        Assert.Null(index.MergedManifest.ToJson()["assemblies"]!["Game.dll"]!["file"]);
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
            $"{{\"format\":\"icicle.contentPack@3\",\"buildTimestamp\":1,\"entries\":{{\"{sha}\":{{\"offset\":9223372036854775800,\"length\":100}}}},\"assets\":{{}},\"ids\":{{}}}}"));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse(
            $"{{\"format\":\"icicle.contentPack@3\",\"buildTimestamp\":1,\"entries\":{{\"{sha}\":{{\"offset\":-1,\"length\":1}}}},\"assets\":{{}},\"ids\":{{}}}}"));
    }

    [Fact]
    public async Task OpenProjectAsyncUsesPrebuiltManifestAndRejectsLegacyLooseFallback()
    {
        var hashA = new string('a', 64);
        var manifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string> { ["Assets/hero.png"] = hashA },
            new Dictionary<string, string> { ["Assets/hero.png"] = "abcd123456" },
            Assemblies: new Dictionary<string, ContentAssemblyEntry>
            {
                ["MyGame.Game.dll"] = new(hashA, 4096),
            },
            GameEntry: new ContentGameEntry("MyGame.Game.dll", "MyGame.Entry", "CreatePlugin"));

        var asmJson = manifest.ToJson()["assemblies"]!["MyGame.Game.dll"]!.AsObject();
        Assert.Null(asmJson["file"]);
        Assert.Equal(hashA, asmJson["sha256"]!.GetValue<string>());
        Assert.Equal(4096L, asmJson["bytes"]!.GetValue<long>());

        // ContentPackToc.Parse is the single fail-closed parser (rejects non-strings & bad entries).
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@3","buildTimestamp":1,"entries":{},"assets":{"Assets/a.txt":123},"ids":{}}"""));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@3","buildTimestamp":1,"entries":{},"assets":{},"ids":{},"assemblies":123}"""));
        foreach (var release in new[] { "42", "{}", """{"plugins":{"icicle.nav":1},"engine":"1","codeInPacks":true,"fonts":true,"packs":"folder"}""", """{"plugins":{},"engine":"1","codeInPacks":true,"fonts":true,"packs":"elsewhere"}""" })
            Assert.Throws<FormatException>(() => ContentPackToc.Parse("{\"format\":\"icicle.contentPack@3\",\"buildTimestamp\":1,\"entries\":{},\"assets\":{},\"ids\":{},\"release\":" + release + "}"));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@3","buildTimestamp":1,"entries":{},"assets":{},"ids":{},"deleted":"not-array"}"""));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@3","buildTimestamp":1,"entries":{},"assets":{},"ids":{},"game":42}"""));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse($"{{\"format\":\"icicle.contentPack@3\",\"buildTimestamp\":1,\"entries\":{{\"{hashA}\":{{\"offset\":0,\"length\":10}}}},\"assets\":{{}},\"ids\":{{}},\"assemblies\":{{\"../evil.dll\":\"{hashA}\"}}}}"));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse("""{"format":"icicle.contentPack@3","buildTimestamp":1,"entries":{},"assets":{},"ids":{},"assemblies":{"Game.dll":"not-hex"}}"""));
        Assert.Throws<FormatException>(() => ContentPackToc.Parse($"{{\"format\":\"icicle.contentPack@3\",\"buildTimestamp\":1,\"entries\":{{\"{hashA}\":{{\"offset\":0,\"length\":0}}}},\"assets\":{{}},\"ids\":{{}},\"assemblies\":{{\"Game.dll\":\"{hashA}\"}}}}"));

        var projToml = TestProject.Manifest(startScene: "abcd123456");
        var opened = await ProjectManifestCodec.OpenProjectAsync(
            "/proj",
            path => path == ProjectManifestCodec.FileName
                ? Task.FromResult(projToml)
                : throw new InvalidOperationException($"Unexpected read: {path}"),
            baked: true,
            readPackedManifest: () => Task.FromResult<AssetManifest?>(manifest));
        Assert.True(opened.Baked);
        Assert.Equal("Assets/hero.png", await opened.GetStartScenePathAsync());

        // Without readPackedManifest, OpenProjectAsync never tries to read loose content/manifest.json.
        var unbaked = await ProjectManifestCodec.OpenProjectAsync(
            "/proj",
            path => path == ProjectManifestCodec.FileName
                ? Task.FromResult(projToml)
                : throw new InvalidOperationException($"Unexpected read: {path}"),
            baked: true);
        Assert.False(unbaked.Baked);

        // Corrupt pack errors point at content packs (.icpak), not legacy manifest.json.
        var packErr = await Assert.ThrowsAsync<IcicleError>(() => ProjectManifestCodec.OpenProjectAsync(
            "/proj",
            _ => Task.FromResult(projToml),
            baked: true,
            readPackedManifest: () => throw new InvalidDataException("corrupt pack")));
        Assert.DoesNotContain("manifest.json", packErr.Message, StringComparison.Ordinal);
        Assert.Contains(".icpak", packErr.Message, StringComparison.Ordinal);

        // Project Manifest errors take precedence over pack loading.
        var manifestErr = await Assert.ThrowsAsync<IcicleError>(() => ProjectManifestCodec.OpenProjectAsync(
            "/proj",
            _ => throw new FileNotFoundException("missing project.icicle"),
            baked: true,
            readPackedManifest: () => throw new InvalidDataException("corrupt pack")));
        Assert.Contains("Project Manifest", manifestErr.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContentPackLayerChecksSliceBoundsAndHostFilesListRejectsTraversal()
    {
        using var ms = new MemoryStream();
        await ContentPack.WriteAsync(ms, new ContentPackWriteRequest
        {
            BuildTimestamp = 100L,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/a.txt"] = "hello"u8.ToArray(),
            },
        });
        var layer = ContentPack.ParseFromMemory(ms.ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(() => layer.ReadSliceAsync(new ContentPackSlice(-1, 1)));
        await Assert.ThrowsAsync<InvalidDataException>(() => layer.ReadSliceAsync(new ContentPackSlice(0, -1)));
        await Assert.ThrowsAsync<InvalidDataException>(() => layer.ReadSliceAsync(new ContentPackSlice(long.MaxValue, 1)));
        await Assert.ThrowsAsync<InvalidDataException>(() => layer.ReadSliceAsync(new ContentPackSlice(3, 5)));
        await Assert.ThrowsAsync<InvalidDataException>(() => layer.ReadSliceAsync(new ContentPackSlice(6, 0)));

        var hostFiles = new ContentPackHostFiles(ContentPackIndex.Build([layer]));
        Assert.Equal(["Assets/a.txt"], await hostFiles.ListAsync(""));
        Assert.Equal(["a.txt"], await hostFiles.ListAsync("Assets/"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => hostFiles.ListAsync("../escape"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => hostFiles.ListAsync("Assets/../secret"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => hostFiles.ListAsync("/etc"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => hostFiles.ListAsync(@"Assets\sub"));
    }

    [Fact]
    public void SelectiveDeltaRestrictsAssetsChunksIdsAndTombstonesToTheSameFiles()
    {
        var selection = Assert.Single(ContentPackPatch.ParseAssetSelectors(["Assets/Keep/"], "Src"));
        var result = ContentPackPatch.ComputeDelta(new ContentPackDeltaInput
        {
            BuildTimestamp = 2,
            AssetFilter = selection.MatchesKey,
            BaseManifest = new AssetManifest(AssetManifest.CurrentFormat,
                new Dictionary<string, string> { ["Assets/Keep/old"] = "old", ["Assets/Other/old"] = "old" },
                new Dictionary<string, string>()),
            CurrentAssets = new Dictionary<string, byte[]> { ["Assets/Keep/a"] = [1], ["Assets/Other/b"] = [2] },
            CurrentIds = new Dictionary<string, string> { ["Assets/Keep/a"] = "a100000001", ["Assets/Other/b"] = "b100000001" },
            CurrentChunks = new Dictionary<string, byte[]> { ["Assets/Keep/a#0"] = [3], ["Assets/Other/b#0"] = [4] },
        });
        Assert.Equal(["Assets/Keep/a"], result.WriteRequest.Assets.Keys);
        Assert.Equal(["Assets/Keep/a"], result.WriteRequest.Ids!.Keys);
        Assert.Equal(["Assets/Keep/a#0"], result.WriteRequest.Chunks!.Keys);
        Assert.Equal(["Assets/Keep/old"], result.WriteRequest.Deleted);
        Assert.Equal(1, result.AddedAssets);
    }

    [Fact]
    public async Task ContentPackPatchValidatesNamesSelectorsAndComputesSubAssetDeltaInProcess()
    {
        Assert.True(ContentPackPatch.IsSafeBundleName("MyGame-1.0"));
        Assert.False(ContentPackPatch.IsSafeBundleName(""));
        Assert.False(ContentPackPatch.IsSafeBundleName("."));
        Assert.False(ContentPackPatch.IsSafeBundleName(".."));
        Assert.False(ContentPackPatch.IsSafeBundleName("foo..bar"));
        Assert.False(ContentPackPatch.IsSafeBundleName("a/b"));
        Assert.False(ContentPackPatch.IsSafeBundleName("a:b"));
        Assert.False(ContentPackPatch.IsSafeBundleName("a*b"));
        Assert.False(ContentPackPatch.IsSafeBundleName("game\0name"));
        Assert.False(ContentPackPatch.IsSafeBundleName("game\nname"));

        Assert.Throws<IcicleError>(() => ContentPackPatch.ParseAssetSelectors(["Src/Game.cs"], "Src"));
        Assert.Throws<IcicleError>(() => ContentPackPatch.ParseAssetSelectors(["Src/helper.txt"], "Src"));
        Assert.Throws<IcicleError>(() => ContentPackPatch.ParseAssetSelectors(["Src/"], "Src"));
        Assert.Throws<IcicleError>(() => ContentPackPatch.ParseAssetSelectors(["Assets/a.glb#mesh"], "Src"));
        Assert.Throws<IcicleError>(() => ContentPackPatch.ParseAssemblySelectors(["Game.cs"]));
        Assert.False(AssetManifest.IsSafeAssemblyName("Game.dll\n"));
        Assert.Throws<IcicleError>(() => ContentPackPatch.ParseDeleteSelectors(["Src/readme.md"], "Src"));

        var subBytes = "mesh-payload"u8.ToArray();
        var subSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(subBytes));
        var baseManifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string> { ["Assets/model.glb#mesh"] = subSha },
            new Dictionary<string, string> { ["Assets/model.glb"] = "idmodel001" });

        // Parent Asset Id removed while sub-asset remains unchanged: tombstone removes old id AND re-emits sub-asset so merged index keeps it without counting it skipped.
        var delta = ContentPackPatch.ComputeDelta(new ContentPackDeltaInput
        {
            BuildTimestamp = 200L,
            BaseManifest = baseManifest,
            CurrentAssets = new Dictionary<string, byte[]> { ["Assets/model.glb#mesh"] = subBytes },
            CurrentIds = new Dictionary<string, string>(),
            CurrentChunks = new Dictionary<string, byte[]>(),
        });

        Assert.Contains("Assets/model.glb", delta.WriteRequest.Deleted!);
        Assert.True(delta.WriteRequest.Assets.ContainsKey("Assets/model.glb#mesh"));
        Assert.Equal(0, delta.UnchangedSkipped);

        // Round-trip through ContentPackIndex confirms merged index keeps sub-asset and drops removed parent id.
        using var baseMs = new MemoryStream();
        await ContentPack.WriteAsync(baseMs, new ContentPackWriteRequest
        {
            BuildTimestamp = 100L,
            Assets = new Dictionary<string, byte[]> { ["Assets/model.glb#mesh"] = subBytes },
            Ids = new Dictionary<string, string> { ["Assets/model.glb"] = "idmodel001" },
        });
        using var patchMs = new MemoryStream();
        await ContentPack.WriteAsync(patchMs, delta.WriteRequest);
        var merged = ContentPackIndex.Build([
            ContentPack.ParseFromMemory(baseMs.ToArray()),
            ContentPack.ParseFromMemory(patchMs.ToArray()),
        ]);
        Assert.True(merged.ContainsAsset("Assets/model.glb#mesh"));
        Assert.False(merged.Ids.ContainsKey("Assets/model.glb"));
    }
}
