using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Icicle.Core;
using Icicle.Host.Native;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Icicle.Hosts.Tests;

public sealed class SplitBundleAndPatchTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-split-test-{Guid.NewGuid():N}");

    public SplitBundleAndPatchTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); }
        catch { }
    }

    private static byte[] CompilePureIl(string assemblyName, string source, params (string Name, byte[] Bytes)[] extraRefs)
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
        foreach (var (_, bytes) in extraRefs)
            refs.Add(MetadataReference.CreateFromImage(bytes));

        var comp = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));

        using var ms = new MemoryStream();
        var res = comp.Emit(ms);
        Assert.True(res.Success, string.Join('\n', res.Diagnostics.Select(d => d.ToString())));
        return ms.ToArray();
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static string WriteBlob(string bakedDir, byte[] data, out string sha256)
    {
        Directory.CreateDirectory(bakedDir);
        sha256 = Sha256Hex(data);
        var name = $"{sha256[..32]}.bin";
        File.WriteAllBytes(Path.Combine(bakedDir, name), data);
        return name;
    }

    private static string MakeGameSource(string pluginName, string helperCall = "") =>
        $$"""
        using System.Text.Json.Nodes;
        using Icicle.Core;
        namespace Demo;
        public sealed class Entry : IPlugin
        {
            public string Name => "{{pluginName}}"{{(helperCall.Length > 0 ? " + " + helperCall : "")}};
            public void Build(IAppBuilder app, JsonObject config) { }
            public static IPlugin CreatePlugin() => new Entry();
        }
        """;

    private string CreateBaseBundle(byte[] gameDll, byte[] assetBytes, byte[] removeAssetBytes)
    {
        var dir = Path.Combine(_tempRoot, "bundle");
        var baked = Path.Combine(dir, "content");
        Directory.CreateDirectory(baked);
        File.WriteAllText(
            Path.Combine(dir, ProjectManifestCodec.FileName),
            "format = \"icicle.project@2\"\ngame = \"icicle.script:Src/Game.cs\"\nassets = \"Assets\"\ncode = \"Src\"\n");

        var assetFile = WriteBlob(baked, assetBytes, out var assetSha);
        var remFile = WriteBlob(baked, removeAssetBytes, out var remSha);
        var gameFile = WriteBlob(baked, gameDll, out var gameSha);

        var manifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string>
            {
                ["Assets/msg.txt"] = assetFile,
                ["Assets/old.txt"] = remFile,
            },
            new Dictionary<string, string>
            {
                ["Assets/msg.txt"] = "idmsg00001",
                ["Assets/old.txt"] = "idold00001",
            },
            Assemblies: new Dictionary<string, ContentAssemblyEntry>
            {
                ["Demo.Game.dll"] = new(gameFile, gameSha, gameDll.Length),
            },
            GameEntry: new ContentGameEntry("Demo.Game.dll", "Demo.Entry", "CreatePlugin"),
            AssetHashes: new Dictionary<string, string>
            {
                [assetFile] = assetSha,
                [remFile] = remSha,
            });
        File.WriteAllText(Path.Combine(baked, "manifest.json"), manifest.ToJsonString());
        return dir;
    }

    private string CreateSignedPatch(
        string folderName,
        string version,
        string? privPem,
        byte[]? gameDll,
        byte[]? msgAsset,
        IReadOnlyList<string>? deleted = null,
        string minEngine = "1.3.0",
        string? maxEngine = null)
    {
        var dir = Path.Combine(_tempRoot, folderName);
        var baked = Path.Combine(dir, "content");
        Directory.CreateDirectory(baked);

        var assets = new Dictionary<string, string>();
        var hashes = new Dictionary<string, string>();
        if (msgAsset is not null)
        {
            var f = WriteBlob(baked, msgAsset, out var sha);
            assets["Assets/msg.txt"] = f;
            hashes[f] = sha;
        }
        Dictionary<string, ContentAssemblyEntry>? asms = null;
        if (gameDll is not null)
        {
            var gf = WriteBlob(baked, gameDll, out var gsha);
            asms = new Dictionary<string, ContentAssemblyEntry>
            {
                ["Demo.Game.dll"] = new(gf, gsha, gameDll.Length),
            };
        }

        var manifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            assets,
            new Dictionary<string, string>(),
            Assemblies: asms,
            Deleted: deleted,
            AssetHashes: hashes.Count > 0 ? hashes : null);
        var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        File.WriteAllBytes(Path.Combine(dir, "manifest.json"), manifestBytes);

        var patch = new PatchManifest(
            PatchManifest.CurrentFormat,
            version,
            "manifest.json",
            Sha256Hex(manifestBytes),
            MinEngineVersion: minEngine,
            MaxEngineVersion: maxEngine,
            CreatedUtc: "2026-12-05T12:00:00Z");
        var patchBytes = Encoding.UTF8.GetBytes(patch.ToJsonString());
        File.WriteAllBytes(Path.Combine(dir, PatchManifest.FileName), patchBytes);

        if (privPem is not null)
        {
            var sig = PatchSignature.Sign(patchBytes, privPem);
            File.WriteAllText(Path.Combine(dir, PatchManifest.SignatureFileName), sig);
        }
        return dir;
    }

    [Fact]
    public void PureIlInspectorAcceptsPureIlAndRejectsNonIlAndNativeHeader()
    {
        var pure = CompilePureIl("Pure.Test", MakeGameSource("pure"));
        Assert.True(PureIlInspector.IsPureIl(pure, out var reason), reason);

        Assert.False(PureIlInspector.IsPureIl("not a pe"u8.ToArray(), out _));

        // Flip ILOnly flag off inside the COR20 header to simulate mixed-mode native code.
        var nonIlOnly = (byte[])pure.Clone();
        int corOffset;
        using (var pe = new PEReader(new MemoryStream(pure, writable: false)))
        {
            corOffset = pe.PEHeaders.CorHeaderStartOffset;
        }
        // CorHeader layout: cb(4), major(2), minor(2), metadata(8), flags(4 at +16), entryToken(4), ..., managedNativeHeader(8 at +64).
        nonIlOnly[corOffset + 16] &= unchecked((byte)~(int)CorFlags.ILOnly);
        Assert.False(PureIlInspector.IsPureIl(nonIlOnly, out _));

        // Populate ManagedNativeHeaderDirectory size (+68) to simulate a ReadyToRun native image.
        var fakeR2R = (byte[])pure.Clone();
        fakeR2R[corOffset + 68] = 64;
        Assert.False(PureIlInspector.IsPureIl(fakeR2R, out _));
    }

    [Fact]
    public void SplitGameLoaderResolvesMultiAssemblyAndEnforcesNoJitGuard()
    {
        var helper = CompilePureIl("Demo.Helper", "namespace Demo; public static class H { public static string Tag() => \"-helper\"; }");
        var game = CompilePureIl("Demo.Game", MakeGameSource("multi", "H.Tag()"), ("Demo.Helper", helper));
        var map = new Dictionary<string, byte[]>
        {
            ["Demo.Helper.dll"] = helper,
            ["Demo.Game.dll"] = game,
        };
        var entry = new ContentGameEntry("Demo.Game.dll", "Demo.Entry", "CreatePlugin");

        using (var loaded = SplitGameLoader.Load(map, entry, noJit: true, isDynamicCodeCompiled: () => false))
        {
            Assert.Equal("multi-helper", loaded.Plugin.Name);
        }

        Assert.Throws<InvalidOperationException>(() =>
            SplitGameLoader.Load(map, entry, noJit: true, isDynamicCodeCompiled: () => true));
    }

    [Fact]
    public async Task BundledPatchStoreUpdatesCodeAndAssetsAtomicallyRejectsTamperAndRollsBackOnCrash()
    {
        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var (_, otherPubPem) = PatchSignature.GenerateKeyPairPem();

        var dllV1 = CompilePureIl("Demo.Game", MakeGameSource("game-v1"));
        var dllV2 = CompilePureIl("Demo.Game", MakeGameSource("game-v2"));
        var dllV3 = CompilePureIl("Demo.Game", MakeGameSource("game-v3"));

        var bundleDir = CreateBaseBundle(dllV1, "hello-v1"u8.ToArray(), "legacy"u8.ToArray());
        var patchDir = Path.Combine(_tempRoot, "patches");

        // 1. Base bundle opens cleanly.
        using (var baseOpen = await BundledPatchStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = patchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
        }))
        {
            Assert.Equal("game-v1", baseOpen.Game.Name);
            Assert.Null(baseOpen.ActivePatchVersion);
            Assert.Equal("hello-v1", Encoding.UTF8.GetString(await baseOpen.PrimarySource.ReadAsync("msg.txt")));
            Assert.Equal("legacy", Encoding.UTF8.GetString(await baseOpen.PrimarySource.ReadAsync("old.txt")));
        }

        // 2. Unsigned / wrong-key / incompatible-version / tampered patches all fail closed.
        var unsigned = CreateSignedPatch("p-unsigned", "1.0.1", privPem: null, dllV2, "hello-v2"u8.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BundledPatchStore.ApplyPatchAsync(unsigned, patchDir, Path.Combine(bundleDir, "content"), "1.3.0", pubPem));

        var patchV2Src = CreateSignedPatch("p-v2", "1.0.2", privPem, dllV2, "hello-v2"u8.ToArray(), deleted: ["Assets/old.txt"]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BundledPatchStore.ApplyPatchAsync(patchV2Src, patchDir, Path.Combine(bundleDir, "content"), "1.3.0", otherPubPem));

        var badVer = CreateSignedPatch("p-badver", "1.0.9", privPem, dllV2, null, minEngine: "2.0.0");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BundledPatchStore.ApplyPatchAsync(badVer, patchDir, Path.Combine(bundleDir, "content"), "1.3.0", pubPem));

        var tamperedSrc = CreateSignedPatch("p-tamper", "1.0.3", privPem, dllV2, "tamper"u8.ToArray());
        var firstBin = Directory.GetFiles(Path.Combine(tamperedSrc, "content"), "*.bin")[0];
        var rawBin = File.ReadAllBytes(firstBin);
        rawBin[0] ^= 0xFF;
        File.WriteAllBytes(firstBin, rawBin);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BundledPatchStore.ApplyPatchAsync(tamperedSrc, patchDir, Path.Combine(bundleDir, "content"), "1.3.0", pubPem));

        // 3. Apply valid signed v2: updates BOTH code and assets, honors tombstone.
        await BundledPatchStore.ApplyPatchAsync(patchV2Src, patchDir, Path.Combine(bundleDir, "content"), "1.3.0", pubPem);
        using (var openV2 = await BundledPatchStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = patchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
        }))
        {
            Assert.Equal("1.0.2", openV2.ActivePatchVersion);
            Assert.Equal("game-v2", openV2.Game.Name);
            Assert.Equal("hello-v2", Encoding.UTF8.GetString(await openV2.PrimarySource.ReadAsync("msg.txt")));
            await Assert.ThrowsAsync<NotFoundError>(() => openV2.PrimarySource.ReadAsync("old.txt"));
            await openV2.MarkBootHealthyAsync();
        }

        // 4. Apply v3 and simulate 2 consecutive startup crashes (never calling MarkBootHealthyAsync) -> auto-rollback to v2.
        var patchV3Src = CreateSignedPatch("p-v3", "1.0.3", privPem, dllV3, "hello-v3"u8.ToArray());
        await BundledPatchStore.ApplyPatchAsync(patchV3Src, patchDir, Path.Combine(bundleDir, "content"), "1.3.0", pubPem);
        for (var attempt = 0; attempt < BundledPatchStore.MaxBootAttempts; attempt++)
        {
            using var crashed = await BundledPatchStore.OpenSplitBundleAsync(new SplitBundleOptions
            {
                BundleDir = bundleDir,
                PatchDir = patchDir,
                EngineVersion = "1.3.0",
                PublicKeyPem = pubPem,
            });
            Assert.Equal("1.0.3", crashed.ActivePatchVersion);
            Assert.Equal("game-v3", crashed.Game.Name);
        }

        using (var rolledBack = await BundledPatchStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = patchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
        }))
        {
            Assert.Equal("1.0.2", rolledBack.ActivePatchVersion);
            Assert.Equal("1.0.3", rolledBack.RolledBackFrom);
            Assert.Equal("game-v2", rolledBack.Game.Name);
        }

        // One more crash on v2 (since the rolledBack boot above did not mark healthy -> 2 total crashes) -> falls back to base v1.
        using (var crashV2 = await BundledPatchStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = patchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
        }))
        {
            Assert.Equal("1.0.2", crashV2.ActivePatchVersion);
        }

        using (var fellBackBase = await BundledPatchStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = patchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
        }))
        {
            Assert.Null(fellBackBase.ActivePatchVersion);
            Assert.Equal("1.0.2", fellBackBase.RolledBackFrom);
            Assert.Equal("game-v1", fellBackBase.Game.Name);
            Assert.Equal("hello-v1", Encoding.UTF8.GetString(await fellBackBase.PrimarySource.ReadAsync("msg.txt")));
        }
    }

    [Fact]
    public void DiscoverEntryTargetResolvesNestedTypesAndInternalMembersAndLoaderRejectsPrivate()
    {
        var dir = Path.Combine(_tempRoot, "entry-target");
        Directory.CreateDirectory(dir);

        var nestedFile = Path.Combine(dir, "Nested.cs");
        File.WriteAllText(nestedFile, """
            using Icicle.Core;
            namespace Demo.Sub;
            internal static class Outer
            {
                internal sealed class Inner : IPlugin
                {
                    public string Name => "nested-inner";
                    internal Inner() { }
                    public void Build(IAppBuilder app, System.Text.Json.Nodes.JsonObject config) { }
                }
            }
            """);
        var target = RoslynGameLoader.DiscoverEntryTarget([nestedFile], nestedFile);
        Assert.Equal("Demo.Sub.Outer+Inner", target.ReflectionType);
        Assert.Equal(".ctor", target.Member);
        Assert.Equal("new global::Demo.Sub.Outer.Inner()", target.Expr);

        var dllNested = CompilePureIl("Nested.Game", File.ReadAllText(nestedFile));
        using (var loaded = SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Nested.Game.dll"] = dllNested },
            new ContentGameEntry("Nested.Game.dll", target.ReflectionType, target.Member)))
        {
            Assert.Equal("nested-inner", loaded.Plugin.Name);
        }

        var internalMethodFile = Path.Combine(dir, "InternalMethod.cs");
        File.WriteAllText(internalMethodFile, """
            using Icicle.Core;
            internal static class InternalGame
            {
                internal static IPlugin CreatePlugin() => new PluginDefinition("internal-method");
                private static IPlugin Secret() => new PluginDefinition("secret");
            }
            """);
        var mTarget = RoslynGameLoader.DiscoverEntryTarget([internalMethodFile], internalMethodFile);
        Assert.Equal("InternalGame", mTarget.ReflectionType);
        Assert.Equal("CreatePlugin", mTarget.Member);

        var dllMethod = CompilePureIl("Method.Game", File.ReadAllText(internalMethodFile));
        using (var loaded = SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Method.Game.dll"] = dllMethod },
            new ContentGameEntry("Method.Game.dll", mTarget.ReflectionType, mTarget.Member)))
        {
            Assert.Equal("internal-method", loaded.Plugin.Name);
        }

        Assert.Throws<InvalidDataException>(() => SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Method.Game.dll"] = dllMethod },
            new ContentGameEntry("Method.Game.dll", "InternalGame", "Secret")));
    }

    [Fact]
    public async Task CorruptPatchJsonRollsBackAndPatchedSceneLoadsFromExternalPatchDir()
    {
        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var dllV1 = CompilePureIl("SceneDemo.Game", """
            using Icicle.Core;
            namespace Demo;
            public static class Entry { public static IPlugin CreatePlugin() => new PluginDefinition("scene-v1"); }
            """);
        var bundleDir = Path.Combine(_tempRoot, "scene-bundle");
        var contentDir = Path.Combine(bundleDir, AssetManifest.ContentDirName);
        Directory.CreateDirectory(contentDir);
        File.WriteAllText(Path.Combine(bundleDir, "project.icicle"), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            startScene = "icicle.scene:sc00000001"
            assets = "Assets"
            code = "Src"
            """);

        var dllSha = Convert.ToHexStringLower(SHA256.HashData(dllV1));
        var dllFile = $"{dllSha[..32]}.bin";
        File.WriteAllBytes(Path.Combine(contentDir, dllFile), dllV1);

        var sceneV1 = Encoding.UTF8.GetBytes("format = \"icicle.scene@1\"\nid = \"sc00000001\"\nname = \"v1-scene\"\n");
        var sceneV1Sha = Convert.ToHexStringLower(SHA256.HashData(sceneV1));
        var sceneV1File = $"{sceneV1Sha[..32]}.bin";
        File.WriteAllBytes(Path.Combine(contentDir, sceneV1File), sceneV1);

        var baseManifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string> { ["Assets/Scenes/main.scene"] = sceneV1File },
            new Dictionary<string, string> { ["Assets/Scenes/main.scene"] = "sc00000001" },
            Assemblies: new Dictionary<string, ContentAssemblyEntry>
            {
                ["SceneDemo.Game.dll"] = new(dllFile, dllSha, dllV1.LongLength),
            },
            GameEntry: new ContentGameEntry("SceneDemo.Game.dll", "Demo.Entry", "CreatePlugin"),
            AssetHashes: new Dictionary<string, string> { [sceneV1File] = sceneV1Sha });
        File.WriteAllText(Path.Combine(contentDir, "manifest.json"), baseManifest.ToJsonString());

        // External patch directory outside bundleDir.
        var externalPatchDir = Path.Combine(_tempRoot, "external-patches");
        var patchSrc = Path.Combine(_tempRoot, "scene-patch-src");
        var patchContent = Path.Combine(patchSrc, AssetManifest.ContentDirName);
        Directory.CreateDirectory(patchContent);
        var sceneV2 = Encoding.UTF8.GetBytes("format = \"icicle.scene@1\"\nid = \"sc00000001\"\nname = \"v2-patched-scene\"\n");
        var sceneV2Sha = Convert.ToHexStringLower(SHA256.HashData(sceneV2));
        var sceneV2File = $"{sceneV2Sha[..32]}.bin";
        File.WriteAllBytes(Path.Combine(patchContent, sceneV2File), sceneV2);
        var patchManifest = new AssetManifest(
            AssetManifest.CurrentFormat,
            new Dictionary<string, string> { ["Assets/Scenes/main.scene"] = sceneV2File },
            new Dictionary<string, string>(),
            AssetHashes: new Dictionary<string, string> { [sceneV2File] = sceneV2Sha });
        var pmBytes = Encoding.UTF8.GetBytes(patchManifest.ToJsonString());
        File.WriteAllBytes(Path.Combine(patchSrc, "manifest.json"), pmBytes);
        var meta = new PatchManifest(PatchManifest.CurrentFormat, "1.0.2", "manifest.json", Convert.ToHexStringLower(SHA256.HashData(pmBytes)), "1.3.0");
        var metaBytes = Encoding.UTF8.GetBytes(meta.ToJsonString());
        File.WriteAllBytes(Path.Combine(patchSrc, PatchManifest.FileName), metaBytes);
        File.WriteAllText(Path.Combine(patchSrc, PatchManifest.SignatureFileName), PatchSignature.Sign(metaBytes, privPem));

        await BundledPatchStore.ApplyPatchAsync(patchSrc, externalPatchDir, contentDir, "1.3.0", pubPem);
        using (var opened = await BundledPatchStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = externalPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
        }))
        {
            Assert.Equal("1.0.2", opened.ActivePatchVersion);
            var sceneDoc = await opened.ReadSceneAsync();
            Assert.NotNull(sceneDoc);
            Assert.Equal("v2-patched-scene", sceneDoc!["name"]?.GetValue<string>());
            await opened.MarkBootHealthyAsync();
        }

        // Corrupt patch.json syntax (triggers JsonException) -> must roll back cleanly to base v1 instead of crashing.
        File.WriteAllText(Path.Combine(externalPatchDir, "1.0.2", PatchManifest.FileName), "{not-valid-json");
        using (var rolledBack = await BundledPatchStore.OpenSplitBundleAsync(new SplitBundleOptions
        {
            BundleDir = bundleDir,
            PatchDir = externalPatchDir,
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
        }))
        {
            Assert.Null(rolledBack.ActivePatchVersion);
            Assert.Equal("1.0.2", rolledBack.RolledBackFrom);
            var baseScene = await rolledBack.ReadSceneAsync();
            Assert.Equal("v1-scene", baseScene!["name"]?.GetValue<string>());
        }
    }
}
