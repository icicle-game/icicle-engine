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
    public async Task BuildPatchEmitsDeltaIcpakSupportsCumulativeDiffAndOverridesBase()
    {
        const long tsBase = 1_796_507_438_000L;
        const long tsPatch1 = 1_796_507_439_000L;
        const long tsPatch2 = 9_223_372_036_854_775_805L; // full 64-bit (> 2^53)

        var projDir = CreateProject("game-proj");
        var fakeNativeDir = CreateFakeNativeDir();

        var dllV1 = ReadSampleDll(typeof(PluginDefinition).Assembly);
        var dllV2 = ReadSampleDll(typeof(Icicle.IO.RootFs).Assembly);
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
            BuildTimestamp = tsBase,
            NativeBuildDir = fakeNativeDir,
            RunProcess = runner,
        });

        var contentDir = Path.Combine(pubRes.OutputDir, AssetManifest.ContentDirName);
        var basePackPath = Path.Combine(contentDir, $"base-{tsBase}.icpak");
        Assert.True(File.Exists(basePackPath));

        // Mutate project: keep unchanged.txt, modify msg.txt, add extra.txt, delete old.txt, update DLL to v2.
        await File.WriteAllBytesAsync(Path.Combine(projDir, "Assets", "msg.txt"), "hello-v2"u8.ToArray());
        await File.WriteAllBytesAsync(Path.Combine(projDir, "Assets", "extra.txt"), "brand-new"u8.ToArray());
        File.Delete(Path.Combine(projDir, "Assets", "old.txt"));
        currentDll = dllV2;

        var patchDir = Path.Combine(_tempRoot, "patches");
        var (code, stdout, stderr) = await RunCliAsync(
            [
                "patch", projDir,
                "--base", pubRes.OutputDir,
                "--out", patchDir,
                "--timestamp", tsPatch1.ToString(),
            ],
            new CliAppOptions { ProcessRunner = runner });

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, stderr);

        var summary = JsonNode.Parse(stdout)!.AsObject();
        Assert.True(summary["ok"]!.GetValue<bool>());
        Assert.Equal(tsPatch1, summary["buildTimestamp"]!.GetValue<long>());
        Assert.Equal(1, summary["addedAssets"]!.GetValue<int>());
        Assert.Equal(1, summary["changedAssets"]!.GetValue<int>());
        Assert.Equal(1, summary["deletedEntries"]!.GetValue<int>());
        Assert.Equal(1, summary["updatedAssemblies"]!.GetValue<int>());
        Assert.True(summary["unchangedSkipped"]!.GetValue<int>() >= 2);
        Assert.Null(summary["signed"]);
        Assert.Null(summary["signaturePath"]);

        var expectedPack = Path.Combine(patchDir, $"patch-{tsPatch1}.icpak");
        Assert.Equal(expectedPack, summary["packPath"]!.GetValue<string>());
        Assert.True(File.Exists(expectedPack));
        Assert.False(File.Exists(expectedPack + ".sig"));
        Assert.False(File.Exists(Path.Combine(patchDir, "manifest.json")));
        Assert.False(File.Exists(Path.Combine(patchDir, "patch.json")));

        using (var patchOpened = OpenedContentPack.Open(expectedPack))
        {
            Assert.Equal(tsPatch1, patchOpened.Toc.BuildTimestamp);
            Assert.Equal(3, patchOpened.Toc.Entries.Count); // msg.txt, extra.txt, Demo.Game.dll
            Assert.Contains("Assets/old.txt", patchOpened.Toc.Deleted!);
            Assert.DoesNotContain("Assets/unchanged.txt", patchOpened.Toc.Assets.Keys);
            Assert.Contains("Demo.Game.dll", patchOpened.Toc.Assemblies!.Keys);
        }

        // Dropping patch1 into content/ resolves higher-timestamp files and tombstones.
        File.Copy(expectedPack, Path.Combine(contentDir, $"patch-{tsPatch1}.icpak"));
        using (var mounted = ContentPackSet.OpenDirectory(contentDir))
        {
            Assert.Equal([tsBase, tsPatch1], mounted.BuildTimestamps);
            var src = mounted.CreateSources([new AssetMount("icicle.content", "Assets/", contentDir)])[0];
            Assert.Equal("hello-v2", Encoding.UTF8.GetString(await src.ReadAsync("msg.txt")));
            Assert.Equal("brand-new", Encoding.UTF8.GetString(await src.ReadAsync("extra.txt")));
            Assert.Equal("same-forever", Encoding.UTF8.GetString(await src.ReadAsync("unchanged.txt")));
            await Assert.ThrowsAsync<NotFoundError>(() => src.ReadAsync("old.txt"));
            var asms = await mounted.ReadMergedAssembliesAsync();
            Assert.Equal(dllV2, asms["Demo.Game.dll"]);
        }

        // Cumulative diff against content/ (base + patch1) emitted to an explicit .icpak path.
        await File.WriteAllBytesAsync(Path.Combine(projDir, "Assets", "msg.txt"), "hello-v3"u8.ToArray());
        var explicitPackOut = Path.Combine(_tempRoot, "custom-patch.icpak");
        var resAssetsOnly = await Patch.BuildPatchAsync(new BuildPatchOptions
        {
            ProjectDir = projDir,
            BasePath = contentDir,
            OutPath = explicitPackOut,
            BuildTimestamp = tsPatch2,
            AssetsOnly = true,
            RunProcess = (_, _, _, _) => throw new InvalidOperationException("Should not invoke dotnet when --assets-only is set."),
        });
        Assert.Equal(tsPatch2, resAssetsOnly.BuildTimestamp);
        Assert.Equal(explicitPackOut, resAssetsOnly.PackPath);
        Assert.Equal(0, resAssetsOnly.AddedAssets);
        Assert.Equal(1, resAssetsOnly.ChangedAssets);
        Assert.Equal(0, resAssetsOnly.DeletedEntries);
        Assert.Equal(0, resAssetsOnly.UpdatedAssemblies);
        Assert.True(File.Exists(explicitPackOut));

        // BasePath also accepts a single .icpak file directly.
        var singleBaseOut = Path.Combine(_tempRoot, "from-single.icpak");
        var resSingle = await Patch.BuildPatchAsync(new BuildPatchOptions
        {
            ProjectDir = projDir,
            BasePath = basePackPath,
            OutPath = singleBaseOut,
            BuildTimestamp = tsBase + 500,
            AssetsOnly = true,
        });
        Assert.Equal(1, resSingle.AddedAssets);
        Assert.Equal(1, resSingle.ChangedAssets);
        Assert.Equal(1, resSingle.DeletedEntries);
    }

    [Fact]
    public async Task PatchRejectsNonIncreasingTimestampRemovedFlagsAndDoesNotTombstoneUidOnlyRemoval()
    {
        const long baseTs = 1_796_507_438_000L;
        var projDir = CreateProject("bad-patch");
        var basePack = Path.Combine(_tempRoot, $"base-{baseTs}.icpak");
        await ContentPackStore.WritePackAtomicAsync(basePack, new ContentPackWriteRequest
        {
            BuildTimestamp = baseTs,
            Assets = new Dictionary<string, byte[]>(),
        });

        var opts = new CliAppOptions();
        // Invalid timestamp syntax and removed flags fail closed.
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(_tempRoot, "o1"), "--timestamp", "../evil", "--assets-only"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(_tempRoot, "o1a"), "--timestamp", "0", "--assets-only"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(_tempRoot, "o1b"), "--patch-version", "1.0.1", "--assets-only"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", "--keygen", "a.pem", "b.pem"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(_tempRoot, "o2"), "--key", "a.pem", "--assets-only"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(_tempRoot, "o3"), "--min-engine", "1.0.0", "--assets-only"], opts)).Code);
        // Equal or lower build timestamp fails closed.
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(_tempRoot, "o1c"), "--timestamp", baseTs.ToString(), "--assets-only"], opts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(_tempRoot, "o1d"), "--timestamp", (baseTs - 1).ToString(), "--assets-only"], opts)).Code);
        // Overwriting an opened base pack file fails closed.
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", basePack, "--timestamp", (baseTs + 1).ToString(), "--assets-only"], opts)).Code);

        // Removing only a .uid sidecar must NOT tombstone a still-present asset.
        var uidProj = CreateProject("uid-proj");
        var uidSidecar = Path.Combine(uidProj, "Assets", "msg.txt.uid");
        await File.WriteAllBytesAsync(uidSidecar, "id = \"ms00000001\"\n"u8.ToArray());
        var baseStage = Path.Combine(_tempRoot, "uid-base");
        await ProjectBaker.BakeAsync(uidProj, baseStage, CliEnginePlugins.OfflineAssets, buildTimestamp: 1_000L);
        File.Delete(uidSidecar);
        var uidPatchDir = Path.Combine(_tempRoot, "uid-patch");
        var uidRes = await Patch.BuildPatchAsync(new BuildPatchOptions
        {
            ProjectDir = uidProj,
            BasePath = baseStage,
            OutPath = uidPatchDir,
            AssetsOnly = true, // omitted BuildTimestamp defaults to current 64-bit UTC Unix ms (> 1000)
        });
        Assert.True(uidRes.BuildTimestamp > 1_700_000_000_000L);
        Assert.Equal(0, uidRes.DeletedEntries);
        using var uidOpened = OpenedContentPack.Open(uidRes.PackPath);
        Assert.Null(uidOpened.Toc.Deleted);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args, CliAppOptions opts)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, new CliIo(stdout, stderr), opts);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static byte[] ReadSampleDll(System.Reflection.Assembly asm)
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
