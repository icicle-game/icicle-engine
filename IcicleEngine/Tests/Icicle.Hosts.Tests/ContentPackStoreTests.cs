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

        // Write unsigned base-1.0.0.icpak pinned by its 56-byte header SHA-256.
        var basePackPath = Path.Combine(contentDir, "base-1.0.0.icpak");
        var (baseHeader, _) = await ContentPackStore.WritePackAtomicAsync(basePackPath, new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 0),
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
            Assert.Equal(new ContentPackVersion(1, 0, 0), open1.HighestVersion);
            Assert.Equal("game-v1", open1.Game.Name);
            Assert.Equal("hello-v1", Encoding.UTF8.GetString(await open1.PrimarySource.ReadAsync("msg.txt")));
            Assert.Equal("scene-v1", (await open1.ReadSceneAsync())!["name"]?.GetValue<string>());
        }

        // 2. Drop signed patch-1.0.1.icpak into content/ and signed patch-1.0.2.icpak into ext-patches/.
        var p101 = Path.Combine(contentDir, "patch-1.0.1.icpak");
        await ContentPackStore.WritePackAtomicAsync(p101, new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 1),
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

        var p102 = Path.Combine(extPatchDir, "patch-1.0.2.icpak");
        await ContentPackStore.WritePackAtomicAsync(p102, new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 2),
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
            Assert.Equal(
                [new ContentPackVersion(1, 0, 0), new ContentPackVersion(1, 0, 1), new ContentPackVersion(1, 0, 2)],
                open3.LoadedVersions);
            Assert.Equal(new ContentPackVersion(1, 0, 2), open3.HighestVersion);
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

        // 6. Duplicate version across content/ and ext-patches/ fails closed.
        var dupPath = Path.Combine(extPatchDir, "dup-1.0.1.icpak");
        await ContentPackStore.WritePackAtomicAsync(dupPath, new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 1),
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
        var rogue = Path.Combine(contentDir, "rogue-9.9.9.icpak");
        await ContentPackStore.WritePackAtomicAsync(rogue, new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(9, 9, 9),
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

        // 8. Tampering a payload byte in patch-1.0.2.icpak fails closed on read (no silent downgrade!).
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
        var realPack = Path.Combine(_tempRoot, "real-1.0.0.icpak");
        await ContentPackStore.WritePackAtomicAsync(realPack, new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 0),
            Assets = new Dictionary<string, byte[]> { ["Assets/a.txt"] = "ok"u8.ToArray() },
        });

        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(dir, "link-1.0.0.icpak");
            File.CreateSymbolicLink(link, realPack);
            Assert.Throws<InvalidDataException>(() => ContentPackSet.OpenFromDirectories([dir]));
        }

        // Non-pure-IL DLL inside pack fails closed.
        var badBundle = Path.Combine(_tempRoot, "bad-il");
        var badContent = Path.Combine(badBundle, AssetManifest.ContentDirName);
        Directory.CreateDirectory(badContent);
        await File.WriteAllTextAsync(Path.Combine(badBundle, ProjectManifestCodec.FileName),
            "format = \"icicle.project@2\"\ngame = \"icicle.script:Src/Game.cs\"\nassets = \"Assets\"\ncode = \"Src\"\n");
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(badContent, "base-1.0.0.icpak"), new ContentPackWriteRequest
        {
            Version = new ContentPackVersion(1, 0, 0),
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
