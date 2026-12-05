using System.Text;
using Icicle.Core;
using Xunit;

namespace Icicle.Core.Tests;

public sealed class OverlayAndPatchTests
{
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);
    private static readonly string HashC = new('c', 64);

    [Fact]
    public void AssetManifestRoundTripsAssembliesGameEntryDeletedAndHashes()
    {
        var manifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string> { ["Assets/hero.png"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.bin" },
            new Dictionary<string, string> { ["Assets/hero.png"] = "abcd123456" },
            Game: "Src/Game.cs",
            Chunks: new Dictionary<string, string> { ["Assets/mesh.glb#0"] = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.bin" },
            Assemblies: new Dictionary<string, ContentAssemblyEntry>
            {
                ["MyGame.Game.dll"] = new("cccccccccccccccccccccccccccccccc.bin", HashC, 4096),
            },
            GameEntry: new ContentGameEntry("MyGame.Game.dll", "MyGame.Entry", "CreatePlugin"),
            Deleted: ["Assets/old.png", "MyGame.Old.dll"],
            AssetHashes: new Dictionary<string, string>
            {
                ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.bin"] = HashA,
                ["bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.bin"] = HashB,
            });

        var parsed = AssetManifest.Parse(manifest.ToJsonString());
        Assert.Equal("MyGame.Game.dll", parsed.GameEntry!.Assembly);
        Assert.Equal("MyGame.Entry", parsed.GameEntry.Type);
        Assert.Equal("CreatePlugin", parsed.GameEntry.Member);
        Assert.Equal(HashC, parsed.Assemblies!["MyGame.Game.dll"].Sha256);
        Assert.Equal(4096, parsed.Assemblies["MyGame.Game.dll"].Bytes);
        Assert.Equal(["Assets/old.png", "MyGame.Old.dll"], parsed.Deleted!);
        Assert.Equal(HashA, parsed.AssetHashes!["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.bin"]);
    }

    [Fact]
    public void AssetManifestRejectsUnsafeAssemblyNameAndBadSha256()
    {
        var badAsm = "{\"format\":\"icicle.assetManifest@1\",\"assets\":{},\"ids\":{},\"assemblies\":{\"../evil.dll\":{\"file\":\"a.bin\",\"sha256\":\"" + HashA + "\",\"bytes\":10}}}";
        Assert.Throws<FormatException>(() => AssetManifest.Parse(badAsm));

        var badHash = """
            {"format":"icicle.assetManifest@1","assets":{},"ids":{},"assemblies":{"Game.dll":{"file":"a.bin","sha256":"not-hex","bytes":10}}}
            """;
        Assert.Throws<FormatException>(() => AssetManifest.Parse(badHash));

        var badBytes = "{\"format\":\"icicle.assetManifest@1\",\"assets\":{},\"ids\":{},\"assemblies\":{\"Game.dll\":{\"file\":\"a.bin\",\"sha256\":\"" + HashA + "\",\"bytes\":0}}}";
        Assert.Throws<FormatException>(() => AssetManifest.Parse(badBytes));

        var badAssetHash = """
            {"format":"icicle.assetManifest@1","assets":{},"ids":{},"assetHashes":{"a.bin":"1234"}}
            """;
        Assert.Throws<FormatException>(() => AssetManifest.Parse(badAssetHash));
    }

    [Fact]
    public async Task OverlayAssetSourceFallsBackRespectsTombstonesAndSwapsAtomically()
    {
        var baseManifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string>
            {
                ["Assets/keep.txt"] = "k1.bin",
                ["Assets/update.txt"] = "u1.bin",
                ["Assets/remove.txt"] = "r1.bin",
            },
            new Dictionary<string, string>
            {
                ["Assets/keep.txt"] = "idkeep0001",
                ["Assets/update.txt"] = "idupdt0001",
                ["Assets/remove.txt"] = "idremv0001",
            },
            Chunks: new Dictionary<string, string>
            {
                ["Assets/mesh.bin"] = "c1.bin",
                ["Assets/remove.txt"] = "cr.bin",
            });
        var baseBlobs = new Dictionary<string, byte[]>
        {
            ["k1.bin"] = "keep-base"u8.ToArray(),
            ["u1.bin"] = "update-v1"u8.ToArray(),
            ["r1.bin"] = "remove-v1"u8.ToArray(),
            ["c1.bin"] = "chunk-v1"u8.ToArray(),
            ["cr.bin"] = "chunk-rem"u8.ToArray(),
        };

        var patchManifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string>
            {
                ["Assets/update.txt"] = "u2.bin",
                ["Assets/added.txt"] = "a2.bin",
            },
            new Dictionary<string, string>
            {
                ["Assets/added.txt"] = "idaddd0002",
            },
            Deleted: ["Assets/remove.txt"]);
        var patchBlobs = new Dictionary<string, byte[]>
        {
            ["u2.bin"] = "update-v2"u8.ToArray(),
            ["a2.bin"] = "added-v2"u8.ToArray(),
        };

        var baseOnly = new OverlayAssetSource(
            "icicle.content",
            "Assets/",
            new ContentAssetLayer(baseManifest, f => Task.FromResult(baseBlobs[f])));

        Assert.Equal("update-v1", Encoding.UTF8.GetString(await baseOnly.ReadAsync("update.txt")));
        Assert.Equal("remove-v1", Encoding.UTF8.GetString(await baseOnly.ReadAsync("remove.txt")));

        var overlay = new OverlayAssetSource(
            "icicle.content",
            "Assets/",
            new ContentAssetLayer(baseManifest, f => Task.FromResult(baseBlobs[f])),
            new ContentAssetLayer(patchManifest, f => Task.FromResult(patchBlobs[f])));

        Assert.Equal("keep-base", Encoding.UTF8.GetString(await overlay.ReadAsync("keep.txt")));
        Assert.Equal("update-v2", Encoding.UTF8.GetString(await overlay.ReadAsync("update.txt")));
        Assert.Equal("added-v2", Encoding.UTF8.GetString(await overlay.ReadAsync("added.txt")));
        await Assert.ThrowsAsync<NotFoundError>(() => overlay.ReadAsync("remove.txt"));
        Assert.Equal("chunk-v1", Encoding.UTF8.GetString((await overlay.ReadChunkAsync("mesh.bin"))!));
        Assert.Null(await overlay.ReadChunkAsync("remove.txt"));

        var listed = await overlay.ListAsync();
        Assert.Equal(["added.txt", "keep.txt", "update.txt"], listed);

        var ids = overlay.GetIds([]).OrderBy(static x => x.Path, StringComparer.Ordinal).ToArray();
        Assert.Equal([("added.txt", "idaddd0002"), ("keep.txt", "idkeep0001"), ("update.txt", "idupdt0001")], ids);
    }

    [Fact]
    public void AssetManifestMergeOverlaysAssembliesAndDropsDeleted()
    {
        var baseManifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string> { ["Assets/a.txt"] = "a1.bin" },
            new Dictionary<string, string>(),
            Assemblies: new Dictionary<string, ContentAssemblyEntry>
            {
                ["Game.dll"] = new("g1.bin", HashA, 100),
                ["Legacy.dll"] = new("l1.bin", HashB, 200),
            },
            GameEntry: new ContentGameEntry("Game.dll", "G.App", "CreatePlugin"));
        var patchManifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string>(),
            new Dictionary<string, string>(),
            Assemblies: new Dictionary<string, ContentAssemblyEntry>
            {
                ["Game.dll"] = new("g2.bin", HashC, 150),
            },
            Deleted: ["Legacy.dll"]);

        var merged = AssetManifest.Merge(baseManifest, patchManifest);
        Assert.Single(merged.Assemblies!);
        Assert.Equal("g2.bin", merged.Assemblies!["Game.dll"].File);
        Assert.Equal("G.App", merged.GameEntry!.Type);
    }

    [Fact]
    public void PatchSignatureSignsVerifiesAndFailsClosedOnTamper()
    {
        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var (_, otherPubPem) = PatchSignature.GenerateKeyPairPem();

        var patch = new PatchManifest(
            PatchManifest.CurrentFormat,
            PatchVersion: "1.3.0-hotfix.1",
            ManifestFile: "manifest.json",
            ManifestSha256: HashA,
            MinEngineVersion: "1.3.0",
            MaxEngineVersion: "1.4.0",
            CreatedUtc: "2026-12-05T12:00:00Z");
        var payload = Encoding.UTF8.GetBytes(patch.ToJsonString());
        var sig = PatchSignature.Sign(payload, privPem);

        Assert.True(PatchSignature.Verify(payload, sig, pubPem));
        Assert.False(PatchSignature.Verify(payload, sig, otherPubPem));
        Assert.False(PatchSignature.Verify(payload, "not-valid-base64!!!", pubPem));
        Assert.False(PatchSignature.Verify(payload, Convert.ToBase64String(new byte[12]), pubPem));

        var tampered = (byte[])payload.Clone();
        tampered[0] ^= 0x01;
        Assert.False(PatchSignature.Verify(tampered, sig, pubPem));

        var parsed = PatchManifest.Parse(Encoding.UTF8.GetString(payload));
        Assert.True(parsed.IsEngineCompatible("1.3.0"));
        Assert.True(parsed.IsEngineCompatible("1.3.5+abc"));
        Assert.True(parsed.IsEngineCompatible("1.4.0"));
        Assert.False(parsed.IsEngineCompatible("1.2.9"));
        Assert.False(parsed.IsEngineCompatible("1.4.1"));
        Assert.False(PatchManifest.TryParseCoreSemVer("v1.3.0", out _));
        Assert.False(PatchManifest.TryParseCoreSemVer("1.3", out _));

        // Wrong JSON types on optional manifest fields fail closed instead of silently becoming null.
        Assert.Throws<FormatException>(() => AssetManifest.Parse("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"assemblies":123}"""));
        Assert.Throws<FormatException>(() => AssetManifest.Parse("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"deleted":"not-array"}"""));
        Assert.Throws<FormatException>(() => AssetManifest.Parse("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"game":42}"""));
        Assert.Throws<FormatException>(() => AssetManifest.Parse("""{"format":"icicle.assetManifest@1","assets":{},"ids":{},"assetHashes":[]}"""));
    }
}
