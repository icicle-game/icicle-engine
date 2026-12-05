using System.Security.Cryptography;
using System.Text;
using Icicle.Core;
using Icicle.Host.Native;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Icicle.Hosts.Tests;

public sealed class ContentPackStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-packstore-{Guid.NewGuid():N}");

    public ContentPackStoreTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static byte[] CompilePureIl(string assemblyName, string source)
    {
#pragma warning disable IL3000
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IPlugin).Assembly.Location),
        };
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
#pragma warning restore IL3000
        foreach (var coreName in new[] { "System.Runtime.dll", "netstandard.dll", "System.Text.Json.dll", "System.Collections.dll" })
        {
            var p = Path.Combine(runtimeDir, coreName);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }

        var comp = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var ms = new MemoryStream();
        var emit = comp.Emit(ms);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return ms.ToArray();
    }

    [Fact]
    public async Task MultiVersionPacksOverrideAssetsScenesAndPureIlAssembliesAndFailClosed()
    {
        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var (_, wrongPubPem) = PatchSignature.GenerateKeyPairPem();

        var dllV1 = CompilePureIl("Demo.Game", """
            using Icicle.Core;
            namespace Demo;
            public static class Entry { public static IPlugin CreatePlugin() => new PluginDefinition("game-v1"); }
            """);
        var dllV2 = CompilePureIl("Demo.Game", """
            using Icicle.Core;
            namespace Demo;
            public static class Entry { public static IPlugin CreatePlugin() => new PluginDefinition("game-v2"); }
            """);
        var dllV3 = CompilePureIl("Demo.Game", """
            using Icicle.Core;
            namespace Demo;
            public static class Entry { public static IPlugin CreatePlugin() => new PluginDefinition("game-v3"); }
            """);

        var bundleDir = Path.Combine(_tempRoot, "bundle");
        var contentDir = Path.Combine(bundleDir, AssetManifest.ContentDirName);
        Directory.CreateDirectory(contentDir);
        await File.WriteAllTextAsync(Path.Combine(bundleDir, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            startScene = "icicle.scene:sc00000001"
            assets = "Assets"
            code = "Src"
            """);

        const long ts1 = 1_796_507_438_000L;
        const long ts2 = 1_796_507_439_000L;
        const long ts3 = 1_796_507_440_000L;

        // Write unsigned base pack pinned by its 64-byte header SHA-256.
        var basePackPath = Path.Combine(contentDir, $"base-{ts1}.icpak");
        var (baseHeader, _) = await ContentPackStore.WritePackAtomicAsync(basePackPath, new ContentPackWriteRequest
        {
            BuildTimestamp = ts1,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/Scenes/main.scene"] = Encoding.UTF8.GetBytes("format = \"icicle.scene@1\"\nid = \"sc00000001\"\nname = \"scene-v1\"\n"),
                ["Assets/msg.txt"] = "hello-v1"u8.ToArray(),
                ["Assets/old.txt"] = "legacy"u8.ToArray(),
            },
            Ids = new Dictionary<string, string>
            {
                ["Assets/Scenes/main.scene"] = "sc00000001",
            },
            Assemblies = new Dictionary<string, byte[]>
            {
                ["Demo.Game.dll"] = dllV1,
            },
            GameEntry = new ContentGameEntry("Demo.Game.dll", "Demo.Entry", "CreatePlugin"),
        });

        var extPatchDir = Path.Combine(_tempRoot, "ext-patches");
        Directory.CreateDirectory(extPatchDir);

        // 1. Open base pack only (pinned header trusted even without base .sig).
        using (var open1 = await ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = extPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }))
        {
            Assert.Equal(ts1, open1.HighestBuildTimestamp);
            Assert.Equal("game-v1", open1.Game.Name);
            Assert.Equal("hello-v1", Encoding.UTF8.GetString(await open1.PrimarySource.ReadAsync("msg.txt")));
            Assert.Equal("scene-v1", (await open1.ReadSceneAsync())!["name"]?.GetValue<string>());
        }

        // 2. Drop signed patch ts2 into content/ and signed patch ts3 into ext-patches/.
        var p101 = Path.Combine(contentDir, $"patch-{ts2}.icpak");
        await ContentPackStore.WritePackAtomicAsync(p101, new ContentPackWriteRequest
        {
            BuildTimestamp = ts2,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/msg.txt"] = "hello-v2"u8.ToArray(),
                ["Assets/Scenes/main.scene"] = Encoding.UTF8.GetBytes("format = \"icicle.scene@1\"\nid = \"sc00000001\"\nname = \"scene-v2\"\n"),
            },
            Assemblies = new Dictionary<string, byte[]>
            {
                ["Demo.Game.dll"] = dllV2,
            },
            Deleted = ["Assets/old.txt"],
            MinEngineVersion = "1.3.0",
        }, privateKeyPem: privPem);

        var p102 = Path.Combine(extPatchDir, $"patch-{ts3}.icpak");
        await ContentPackStore.WritePackAtomicAsync(p102, new ContentPackWriteRequest
        {
            BuildTimestamp = ts3,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/msg.txt"] = "hello-v3"u8.ToArray(),
            },
            Assemblies = new Dictionary<string, byte[]>
            {
                ["Demo.Game.dll"] = dllV3,
            },
            MinEngineVersion = "1.3.0",
            MaxEngineVersion = "1.9.0",
        }, privateKeyPem: privPem);

        using (var open3 = await ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = extPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }))
        {
            Assert.Equal([ts1, ts2, ts3], open3.LoadedBuildTimestamps);
            Assert.Equal(ts3, open3.HighestBuildTimestamp);
            Assert.Equal("game-v3", open3.Game.Name);
            Assert.Equal("hello-v3", Encoding.UTF8.GetString(await open3.PrimarySource.ReadAsync("msg.txt")));
            Assert.Equal("scene-v2", (await open3.ReadSceneAsync())!["name"]?.GetValue<string>());
            await Assert.ThrowsAsync<NotFoundError>(() => open3.PrimarySource.ReadAsync("old.txt"));
        }

        // 3. Wrong public key fails closed.
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = extPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = wrongPubPem,
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }));

        // 4. Incompatible engine version fails closed.
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = extPatchDir,
            EngineVersion = "2.0.0",
            PublicKeyPem = pubPem,
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }));

        // 5. Missing explicit PatchDir fails closed.
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = Path.Combine(_tempRoot, "does-not-exist"),
            EngineVersion = "1.3.0",
        }));

        // 6. Duplicate build timestamp across content/ and ext-patches/ fails closed.
        var dupPath = Path.Combine(extPatchDir, $"dup-{ts2}.icpak");
        await ContentPackStore.WritePackAtomicAsync(dupPath, new ContentPackWriteRequest
        {
            BuildTimestamp = ts2,
            Assets = new Dictionary<string, byte[]>(),
        }, privateKeyPem: privPem);
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = extPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }));
        File.Delete(dupPath);
        File.Delete(dupPath + ".sig");

        // 7. Unsigned extra pack dropped directly into content/ fails closed when PublicKeyPem is set.
        var rogue = Path.Combine(contentDir, "rogue-9999999999999.icpak");
        await ContentPackStore.WritePackAtomicAsync(rogue, new ContentPackWriteRequest
        {
            BuildTimestamp = 9_999_999_999_999L,
            Assets = new Dictionary<string, byte[]> { ["Assets/msg.txt"] = "hacked"u8.ToArray() },
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = extPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }));
        File.Delete(rogue);

        // 8. Oversized .sig file fails closed before allocating past budget.
        var p102Sig = p102 + ContentPack.SignatureExtension;
        var origSig = await File.ReadAllBytesAsync(p102Sig);
        await File.WriteAllBytesAsync(p102Sig, new byte[OpenedContentPack.MaxSignatureFileBytes + 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = extPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }));
        await File.WriteAllBytesAsync(p102Sig, origSig);

        // 9. BasePackHeaderSha256 requires PublicKeyPem and rejects deleting the pinned base pack (even if signed patches remain).
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            EngineVersion = "1.3.0",
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }));
        var movedBase = Path.Combine(_tempRoot, "moved-base.icpak");
        File.Move(basePackPath, movedBase);
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = extPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
            BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
        }));
        File.Move(movedBase, basePackPath);

        // 10. Symlinked bundle directory fails closed in OpenPath and out-of-bounds ReadVerifiedSliceAsync fails closed.
        if (!OperatingSystem.IsWindows())
        {
            var symBundle = Path.Combine(_tempRoot, "sym-bundle");
            File.CreateSymbolicLink(symBundle, bundleDir);
            Assert.Throws<InvalidDataException>(() => ContentPackSet.OpenPath(symBundle));
        }
        using (var direct = OpenedContentPack.Open(basePackPath))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                direct.ReadVerifiedSliceAsync(new ContentPackSlice(direct.Header.TocOffset, 16), new string('0', 64)));
        }

        // 11. Tampering a payload byte in patch-1.0.2.icpak fails closed on read (no silent downgrade!).
        var raw = await File.ReadAllBytesAsync(p102);
        raw[ContentPack.HeaderSize] ^= 0xFF;
        await File.WriteAllBytesAsync(p102, raw);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            using var tampered = await ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
            {
                BundleDir = bundleDir,
                PatchDir = extPatchDir,
                EngineVersion = "1.3.0",
                PublicKeyPem = pubPem,
                BasePackHeaderSha256 = baseHeader.HeaderSha256Hex,
            });
            _ = await tampered.PrimarySource.ReadAsync("msg.txt");
        });
    }

    [Fact]
    public async Task RejectsSymlinkPackFilesAndNonPureIlAssemblies()
    {
        var dir = Path.Combine(_tempRoot, "sym");
        Directory.CreateDirectory(dir);
        var realPack = Path.Combine(_tempRoot, "real-1796507438000.icpak");
        await ContentPackStore.WritePackAtomicAsync(realPack, new ContentPackWriteRequest
        {
            BuildTimestamp = 1_796_507_438_000L,
            Assets = new Dictionary<string, byte[]> { ["Assets/a.txt"] = "ok"u8.ToArray() },
        });

        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(dir, "link-1796507438000.icpak");
            File.CreateSymbolicLink(link, realPack);
            Assert.Throws<InvalidDataException>(() => ContentPackSet.OpenFromDirectories([dir]));
        }

        // Non-pure-IL DLL inside pack fails closed.
        var badBundle = Path.Combine(_tempRoot, "bad-il");
        var badContent = Path.Combine(badBundle, AssetManifest.ContentDirName);
        Directory.CreateDirectory(badContent);
        await File.WriteAllTextAsync(Path.Combine(badBundle, ProjectManifestCodec.FileName),
            "format = \"icicle.project@2\"\ngame = \"icicle.script:Src/Game.cs\"\nassets = \"Assets\"\ncode = \"Src\"\n");
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(badContent, "base-1796507438000.icpak"), new ContentPackWriteRequest
        {
            BuildTimestamp = 1_796_507_438_000L,
            Assets = new Dictionary<string, byte[]>(),
            Assemblies = new Dictionary<string, byte[]> { ["Bad.Game.dll"] = new byte[128] },
            GameEntry = new ContentGameEntry("Bad.Game.dll", "Bad", "CreatePlugin"),
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = badBundle,
            EngineVersion = "1.3.0",
        }));
    }
}
