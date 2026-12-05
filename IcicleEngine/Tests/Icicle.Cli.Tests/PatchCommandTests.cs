using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Native;
using Xunit;

namespace Icicle.Cli.Tests;

public sealed class PatchCommandTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-patch-test-{Guid.NewGuid():N}");

    public PatchCommandTests() => Directory.CreateDirectory(_tempRoot);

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

    [Fact]
    public async Task KeygenWritesValidP256PairWithRestrictedPrivateKeyPermissions()
    {
        var privPath = Path.Combine(_tempRoot, "keys", "patch-priv.pem");
        var pubPath = Path.Combine(_tempRoot, "keys", "patch-pub.pem");

        var (code, stdout, stderr) = await RunCliAsync(["patch", "--keygen", privPath, pubPath], new CliAppOptions());
        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr);

        var json = JsonNode.Parse(stdout)!.AsObject();
        Assert.True(json["ok"]!.GetValue<bool>());
        Assert.True(File.Exists(privPath));
        Assert.True(File.Exists(pubPath));

        var privPem = await File.ReadAllTextAsync(privPath, Encoding.UTF8);
        var pubPem = await File.ReadAllTextAsync(pubPath, Encoding.UTF8);
        Assert.True(PatchSignature.IsValidPublicKeyPem(pubPem));

        var payload = "icicle-patch-test"u8.ToArray();
        var sig = PatchSignature.Sign(payload, privPem);
        Assert.True(PatchSignature.Verify(payload, sig, pubPem));

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(privPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);

            // Reject writing keys through a symbolic link.
            var realTarget = Path.Combine(_tempRoot, "real.pem");
            await File.WriteAllTextAsync(realTarget, "keep");
            var symPath = Path.Combine(_tempRoot, "sym-priv.pem");
            File.CreateSymbolicLink(symPath, realTarget);
            var bad = await RunCliAsync(["patch", "--keygen", symPath, pubPath], new CliAppOptions());
            Assert.NotEqual(0, bad.Code);
            Assert.Equal("keep", await File.ReadAllTextAsync(realTarget));
        }
    }

    [Fact]
    public async Task BuildPatchDiffsAssetsAndAssembliesAtomicallySignsAndAppliesViaPatchStore()
    {
        var projDir = CreateProject("game-proj");
        var fakeNativeDir = CreateFakeNativeDir();
        var (privPem, pubPem) = PatchSignature.GenerateKeyPairPem();
        var privPath = Path.Combine(_tempRoot, "priv.pem");
        var pubPath = Path.Combine(_tempRoot, "pub.pem");
        await File.WriteAllTextAsync(privPath, privPem, Encoding.UTF8);
        await File.WriteAllTextAsync(pubPath, pubPem, Encoding.UTF8);

        var dllV1 = ReadPureIlDll(typeof(PluginDefinition).Assembly);
        var dllV2 = ReadPureIlDll(typeof(PatchManifest).Assembly);
        // Ensure distinct DLL bytes between v1 and v2.
        if (dllV1.SequenceEqual(dllV2))
            dllV2 = ReadPureIlDll(typeof(Icicle.IO.RootFs).Assembly);
        Assert.False(dllV1.SequenceEqual(dllV2));

        var currentDll = dllV1;
        PublishProcessRunner runner = async (_, args, _, ct) =>
        {
            var outDir = args[args.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(outDir);
            if (args[0] == "build")
            {
                await File.WriteAllBytesAsync(Path.Combine(outDir, "Demo.Game.dll"), currentDll, ct);
                await File.WriteAllBytesAsync(Path.Combine(outDir, "Icicle.Core.dll"), dllV1, ct);
            }
            else
            {
                var exe = OperatingSystem.IsWindows() ? "Demo.exe" : "Demo";
                await File.WriteAllBytesAsync(Path.Combine(outDir, exe), [0x7f, 0x45, 0x4c, 0x46], ct);
            }
            return new PublishProcessResult(0, "ok", string.Empty);
        };

        var pubRes = await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Desktop,
            Profile = PublishProfile.Split,
            OutDir = Path.Combine(_tempRoot, "rel"),
            Name = "Demo",
            EngineVersion = "1.3.0",
            PublicKeyPem = pubPem,
            NativeBuildDir = fakeNativeDir,
            RunProcess = runner,
        });

        // Mutate project: keep unchanged.txt, modify msg.txt, add extra.txt, delete old.txt, update DLL to v2.
        await File.WriteAllTextAsync(Path.Combine(projDir, "Assets", "msg.txt"), "hello-v2", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(projDir, "Assets", "extra.txt"), "brand-new", Encoding.UTF8);
        File.Delete(Path.Combine(projDir, "Assets", "old.txt"));
        currentDll = dllV2;

        var patchOut = Path.Combine(_tempRoot, "patch-1.0.2");
        var (code, stdout, stderr) = await RunCliAsync(
            [
                "patch", projDir,
                "--base", pubRes.OutputDir,
                "--out", patchOut,
                "--patch-version", "1.0.2",
                "--min-engine", "1.3.0",
                "--max-engine", "1.9.9",
                "--key", privPath,
            ],
            new CliAppOptions { ProcessRunner = runner });

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr);

        var summary = JsonNode.Parse(stdout)!.AsObject();
        Assert.True(summary["ok"]!.GetValue<bool>());
        Assert.Equal("1.0.2", summary["patchVersion"]!.GetValue<string>());
        Assert.Equal(1, summary["addedAssets"]!.GetValue<int>());
        Assert.Equal(1, summary["changedAssets"]!.GetValue<int>());
        Assert.Equal(1, summary["deletedEntries"]!.GetValue<int>());
        Assert.Equal(1, summary["updatedAssemblies"]!.GetValue<int>());
        Assert.True(summary["unchangedSkipped"]!.GetValue<int>() >= 2);
        Assert.True(summary["signed"]!.GetValue<bool>());

        // Only added/changed asset blobs + updated assembly blob should be copied into content/.
        var shippedBins = Directory.GetFiles(Path.Combine(patchOut, AssetManifest.ContentDirName), "*.bin");
        Assert.Equal(3, shippedBins.Length);
        Assert.True(File.Exists(Path.Combine(patchOut, PatchManifest.FileName)));
        Assert.True(File.Exists(Path.Combine(patchOut, PatchManifest.SignatureFileName)));
        Assert.True(File.Exists(Path.Combine(patchOut, "manifest.json")));

        var patchManifest = AssetManifest.Parse(await File.ReadAllTextAsync(Path.Combine(patchOut, "manifest.json")));
        Assert.Contains("Assets/old.txt", patchManifest.Deleted!);
        Assert.DoesNotContain("Assets/unchanged.txt", patchManifest.Assets.Keys);
        Assert.Contains("Demo.Game.dll", patchManifest.Assemblies!.Keys);

        // Must pass full BundledPatchStore.ApplyPatchAsync signature + hash + pure-IL verification!
        var installedMeta = await BundledPatchStore.ApplyPatchAsync(
            patchOut,
            Path.Combine(pubRes.OutputDir, "patches"),
            Path.Combine(pubRes.OutputDir, AssetManifest.ContentDirName),
            "1.3.0",
            pubPem);
        Assert.Equal("1.0.2", installedMeta.PatchVersion);

        // --assets-only skips rebuilding customer assemblies.
        var assetsOnlyOut = Path.Combine(_tempRoot, "patch-assets-only");
        var resAssetsOnly = await Patch.BuildPatchAsync(new BuildPatchOptions
        {
            ProjectDir = projDir,
            BasePath = Path.Combine(pubRes.OutputDir, AssetManifest.ManifestRelativePath),
            OutDir = assetsOnlyOut,
            PatchVersion = "1.0.3",
            AssetsOnly = true,
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("Should not invoke dotnet when --assets-only is set."),
        });
        Assert.Equal(0, resAssetsOnly.UpdatedAssemblies);
        Assert.False(resAssetsOnly.Signed);
        Assert.False(File.Exists(Path.Combine(assetsOnlyOut, PatchManifest.SignatureFileName)));
    }

    [Fact]
    public async Task PatchRejectsUnsafeVersionInvalidKeyAndInvertedEngineRange()
    {
        var projDir = CreateProject("bad-patch");
        var baseManifestPath = Path.Combine(_tempRoot, "base-manifest.json");
        await File.WriteAllTextAsync(
            baseManifestPath,
            new AssetManifest(AssetManifest.CurrentFormat, new Dictionary<string, string>(), new Dictionary<string, string>()).ToJsonString());

        var badKey = Path.Combine(_tempRoot, "not-priv.pem");
        var (_, pubPem) = PatchSignature.GenerateKeyPairPem();
        await File.WriteAllTextAsync(badKey, pubPem);

        var opts = new CliAppOptions();
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", baseManifestPath, "--out", Path.Combine(_tempRoot, "o1"), "--patch-version", "../evil", "--assets-only"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", baseManifestPath, "--out", Path.Combine(_tempRoot, "o2"), "--patch-version", "1.0.1", "--key", badKey, "--assets-only"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", baseManifestPath, "--out", Path.Combine(_tempRoot, "o3"), "--patch-version", "1.0.1", "--min-engine", "2.0.0", "--max-engine", "1.0.0", "--assets-only"], opts)).Code);

        // PatchManifest.Parse rejects inverted min/max engine versions and non-string values.
        var validSha = new string('a', 64);
        Assert.Throws<FormatException>(() => PatchManifest.Parse(
            $"{{\"format\":\"icicle.patch@1\",\"patchVersion\":\"1.0.1\",\"manifestFile\":\"manifest.json\",\"manifestSha256\":\"{validSha}\",\"minEngineVersion\":\"2.0.0\",\"maxEngineVersion\":\"1.0.0\"}}"));
        Assert.Throws<FormatException>(() => PatchManifest.Parse(
            $"{{\"format\":\"icicle.patch@1\",\"patchVersion\":\"1.0.1\",\"manifestFile\":\"manifest.json\",\"manifestSha256\":\"{validSha}\",\"minEngineVersion\":123}}"));

        // Removing only a .uid sidecar must NOT tombstone a still-present asset.
        var uidProj = CreateProject("uid-proj");
        var uidSidecar = Path.Combine(uidProj, "Assets", "msg.txt.uid");
        await File.WriteAllTextAsync(uidSidecar, "id = \"ms00000001\"\n");
        var baseStage = Path.Combine(_tempRoot, "uid-base");
        await ProjectBaker.BakeAsync(uidProj, baseStage, CliEnginePlugins.OfflineAssets);
        File.Delete(uidSidecar);
        var uidPatchOut = Path.Combine(_tempRoot, "uid-patch");
        var uidRes = await Patch.BuildPatchAsync(new BuildPatchOptions
        {
            ProjectDir = uidProj,
            BasePath = baseStage,
            OutDir = uidPatchOut,
            PatchVersion = "1.0.4",
            AssetsOnly = true,
        });
        Assert.Equal(0, uidRes.DeletedEntries);
        var uidManifest = AssetManifest.Parse(await File.ReadAllTextAsync(Path.Combine(uidPatchOut, "manifest.json")));
        Assert.Null(uidManifest.Deleted);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args, CliAppOptions opts)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, new CliIo(stdout, stderr), opts);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static byte[] ReadPureIlDll(System.Reflection.Assembly asm)
    {
#pragma warning disable IL3000
        return File.ReadAllBytes(asm.Location);
#pragma warning restore IL3000
    }

    private string CreateFakeNativeDir()
    {
        var dir = Path.Combine(_tempRoot, $"native-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text" })
            File.WriteAllBytes(Path.Combine(dir, Publish.SharedLibFileName(lib)), [1, 2, 3, 4]);
        return dir;
    }

    private string CreateProject(string name)
    {
        var root = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(Path.Combine(root, "Src"));
        Directory.CreateDirectory(Path.Combine(root, "Assets", "Scenes"));
        File.WriteAllText(Path.Combine(root, "project.icicle"), """
            format = "icicle.project@2"
            game = "icicle.script:gm00000001"
            startScene = "icicle.scene:sc00000001"
            assets = "Assets"
            code = "Src"
            """);
        File.WriteAllText(Path.Combine(root, "Src", "SampleGame.cs"), """
            using Icicle.Core;
            public static class SampleGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.sample");
            }
            """);
        File.WriteAllText(Path.Combine(root, "Src", "SampleGame.cs.uid"), "id = \"gm00000001\"\n");
        File.WriteAllText(Path.Combine(root, "Assets", "Scenes", "main.scene"), """
            id = "sc00000001"
            format = "icicle.scene@1"
            """);
        File.WriteAllText(Path.Combine(root, "Assets", "unchanged.txt"), "same-forever");
        File.WriteAllText(Path.Combine(root, "Assets", "msg.txt"), "hello-v1");
        File.WriteAllText(Path.Combine(root, "Assets", "old.txt"), "remove-me");
        return root;
    }
}
