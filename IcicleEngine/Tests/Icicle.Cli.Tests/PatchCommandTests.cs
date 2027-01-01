using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor;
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
        var dllV2 = ReadSampleDll(typeof(Icicle.Host.Native.RootFs).Assembly);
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

    [Theory]
    [InlineData(PublishProfile.Split)]
    [InlineData(PublishProfile.Aot)]
    public async Task APatchOfAProjectWithOtherPluginsThanThePublishedGameIsRefused(PublishProfile profile)
    {
        var projDir = CreateProject($"needs-{profile}");
        var gameDll = ReadSampleDll(typeof(PluginDefinition).Assembly);
        PublishProcessRunner runner = async (_, args, _, ct) =>
        {
            var outDir = args[args.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(outDir);
            await File.WriteAllBytesAsync(Path.Combine(outDir, args[0] == "build" ? "Demo.Game.dll" : OperatingSystem.IsWindows() ? "Demo.exe" : "Demo"), gameDll, ct);
            return new PublishProcessResult(0, "ok", string.Empty);
        };
        var manifest = Path.Combine(projDir, "project.icicle");
        var bare = await File.ReadAllTextAsync(manifest);
        Task ListAsync(string tables) => File.WriteAllTextAsync(manifest, $"{bare}\n{tables}\n");
        Task<PublishProjectResult> PublishAsync(string name) => Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = PublishTarget.Desktop,
            Profile = profile,
            OutDir = Path.Combine(_tempRoot, $"{name}-{profile}"),
            Name = "Demo",
            BuildTimestamp = 1_000L,
            NativeBuildDir = CreateFakeNativeDir(),
            RunProcess = runner,
        });
        await ListAsync("[plugins.\"icicle.nav\"]\n[plugins.\"icicle.physics.jolt\"]\nmaxBodies = 2000");
        var published = await PublishAsync("rel");
        Task<PatchProjectResult> PatchAsync(string name) => Patch.BuildPatchAsync(new BuildPatchOptions
        {
            ProjectDir = projDir,
            BasePath = published.OutputDir,
            OutPath = Path.Combine(_tempRoot, $"{name}-{profile}.icpak"),
            AssetsOnly = true,
        });

        await ListAsync("[plugins.\"icicle.particles\"]\n[plugins.\"icicle.physics.jolt\"]\nmaxBodies = 3000");
        var error = await Assert.ThrowsAsync<IcicleError>(() => PatchAsync("other"));
        Assert.Equal("project.icicle has other [plugins] than the published Game: icicle.nav, icicle.particles, icicle.physics.jolt.", error.Message);
        Assert.Equal("Publish the Game again.", error.Hint);

        // Neither the order of the tables nor that of what else the file says matters.
        await ListAsync("[plugins.\"icicle.physics.jolt\"]\nmaxBodies = 2000\n[plugins.\"icicle.nav\"]");
        await PatchAsync("same");

        await ListAsync("");
        published = await PublishAsync("without-plugins");
        await ListAsync("[plugins.\"icicle.nav\"]");
        error = await Assert.ThrowsAsync<IcicleError>(() => PatchAsync("first-plugin"));
        Assert.Equal("project.icicle has other [plugins] than the published Game: icicle.nav.", error.Message);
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
            Release = SplitRelease,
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
        // So does the name of a base pack, here or in any folder, for the patch is put beside it.
        foreach (var folder in new[] { _tempRoot, Path.Combine(_tempRoot, "elsewhere") })
        {
            var named = await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(folder, Path.GetFileName(basePack)), "--timestamp", (baseTs + 1).ToString(), "--assets-only"], opts);
            Assert.NotEqual(0, named.Code);
            Assert.Contains("must not have the name of a base content pack", named.Stdout);
        }
        // All else is right.
        Assert.Equal(0, (await RunCliAsync(["patch", projDir, "--base", basePack, "--out", Path.Combine(_tempRoot, "o4"), "--timestamp", (baseTs + 1).ToString(), "--assets-only"], opts)).Code);
        // A pack that is no release says nothing of what it can take.
        var loose = await RunCliAsync(["patch", projDir, "--base", Path.Combine(_tempRoot, "o4"), "--out", Path.Combine(_tempRoot, "o5"), "--assets-only"], opts);
        Assert.Equal(2, loose.Code);
        Assert.Contains("has no base Content Pack of a published Game", loose.Stdout);

        // Removing only a .uid sidecar must NOT tombstone a still-present asset.
        var uidProj = CreateProject("uid-proj");
        var uidSidecar = Path.Combine(uidProj, "Assets", "msg.txt.uid");
        await File.WriteAllBytesAsync(uidSidecar, "id = \"ms00000001\"\n"u8.ToArray());
        var baseStage = Path.Combine(_tempRoot, "uid-base");
        await ProjectBaker.BakeAsync(uidProj, baseStage, CliEnginePlugins.Default, buildTimestamp: 1_000L);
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

    [Fact]
    public async Task SelectivePackSupportsAssetsAssembliesAndDeletesWithoutBaseAndRejectsCsSourceFiles()
    {
        var projDir = CreateProject("selective-proj");
        Directory.CreateDirectory(Path.Combine(projDir, "Assets", "UI"));
        await File.WriteAllBytesAsync(Path.Combine(projDir, "Assets", "UI", "hud.txt"), "hud-v1"u8.ToArray());
        await File.WriteAllBytesAsync(Path.Combine(projDir, "Assets", "UI", "icon.txt"), "icon-v1"u8.ToArray());

        var gameDll = ReadSampleDll(typeof(PluginDefinition).Assembly);
        var sharedDll = ReadSampleDll(typeof(Icicle.Host.Native.RootFs).Assembly);
        var buildInvoked = 0;
        PublishProcessRunner runner = async (_, args, _, ct) =>
        {
            buildInvoked++;
            var outDir = args[args.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(outDir);
            await File.WriteAllBytesAsync(Path.Combine(outDir, "Demo.Game.dll"), gameDll, ct);
            await File.WriteAllBytesAsync(Path.Combine(outDir, "Demo.Shared.dll"), sharedDll, ct);
            return new PublishProcessResult(0, "ok", string.Empty);
        };
        var cliOpts = new CliAppOptions { ProcessRunner = runner };

        // 1. Asset-only selective pack (no --base) skips dotnet build and packs ONLY selected file/folder.
        var assetPack = Path.Combine(_tempRoot, "sel-assets.icpak");
        var (rc1, _, err1) = await RunCliAsync(
            ["patch", projDir, "--out", assetPack, "--timestamp", "5000", "--asset", "Assets/UI/", "--asset", "Assets/msg.txt"],
            cliOpts);
        Assert.Equal(0, rc1);
        Assert.Equal(string.Empty, err1);
        Assert.Equal(0, buildInvoked);
        using (var opened = OpenedContentPack.Open(assetPack))
        {
            await opened.VerifyFileCrc32Async();
            Assert.Equal(["Assets/UI/hud.txt", "Assets/UI/icon.txt", "Assets/msg.txt"], opened.Toc.Assets.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray());
            Assert.Null(opened.Toc.Assemblies);
        }

        // 2. Assembly-only selective pack (no --base) packs ONLY the chosen .dll (never .cs files or assets).
        var asmPack = Path.Combine(_tempRoot, "sel-asm.icpak");
        var (rc2, _, err2) = await RunCliAsync(
            ["patch", projDir, "--out", asmPack, "--timestamp", "6000", "--name", "Demo", "--assembly", "Demo.Shared.dll"],
            cliOpts);
        Assert.Equal(0, rc2);
        Assert.Equal(string.Empty, err2);
        Assert.Equal(1, buildInvoked);
        using (var opened = OpenedContentPack.Open(asmPack))
        {
            Assert.Empty(opened.Toc.Assets);
            Assert.Equal(["Demo.Shared.dll"], opened.Toc.Assemblies!.Keys.ToArray());
            Assert.Null(opened.Toc.GameEntry);
        }

        // 3. Explicit --delete tombstone pack (no --base) skips both asset collection and dotnet build.
        var delPack = Path.Combine(_tempRoot, "sel-del.icpak");
        var (rc3, _, err3) = await RunCliAsync(
            ["patch", projDir, "--out", delPack, "--timestamp", "7000", "--delete", "Assets/old.txt", "--delete", "Demo.Legacy.dll"],
            cliOpts);
        Assert.Equal(0, rc3);
        Assert.Equal(string.Empty, err3);
        Assert.Equal(1, buildInvoked);
        using (var opened = OpenedContentPack.Open(delPack))
        {
            Assert.Empty(opened.Toc.Assets);
            Assert.Equal(["Assets/old.txt", "Demo.Legacy.dll"], opened.Toc.Deleted!);
        }

        var release = Path.Combine(_tempRoot, "base-5000.icpak");
        await ContentPackStore.WritePackAtomicAsync(release, new ContentPackWriteRequest
        {
            BuildTimestamp = 5000,
            Assets = new[] { "Assets/UI/hud.txt", "Assets/UI/icon.txt", "Assets/msg.txt" }.ToDictionary(static path => path, path => File.ReadAllBytes(Path.Combine(projDir, path))),
            Release = SplitRelease,
        });

        // 4. Selective diff combined with --base only diffs chosen assets (ignores unrelated changes).
        await File.WriteAllBytesAsync(Path.Combine(projDir, "Assets", "msg.txt"), "msg-v2"u8.ToArray());
        await File.WriteAllBytesAsync(Path.Combine(projDir, "Assets", "UI", "hud.txt"), "hud-v2"u8.ToArray());
        var scopedDiff = Path.Combine(_tempRoot, "scoped-diff.icpak");
        var (rc4, _, _) = await RunCliAsync(
            ["patch", projDir, "--base", release, "--out", scopedDiff, "--timestamp", "5500", "--asset", "Assets/UI/"],
            cliOpts);
        Assert.Equal(0, rc4);
        using (var opened = OpenedContentPack.Open(scopedDiff))
            Assert.Equal(["Assets/UI/hud.txt"], opened.Toc.Assets.Keys.ToArray());

        // 5. Code per-.cs file is rejected fail-closed across --asset, --assembly, and --delete.
        var badCsAsset = await RunCliAsync(["patch", projDir, "--out", Path.Combine(_tempRoot, "b1.icpak"), "--asset", "Src/SampleGame.cs"], cliOpts);
        Assert.NotEqual(0, badCsAsset.Code);
        Assert.Equal("--asset takes no source file (\"Src/SampleGame.cs\"): code goes into a patch by its compiled assembly, --assembly <Name.dll>.",
            (string?)JsonNode.Parse(badCsAsset.Stdout)!["errors"]![0]!["message"]);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--out", Path.Combine(_tempRoot, "b2.icpak"), "--asset", "Src/"], cliOpts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--out", Path.Combine(_tempRoot, "b3.icpak"), "--assembly", "SampleGame.cs"], cliOpts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--out", Path.Combine(_tempRoot, "b4.icpak"), "--delete", "Src/SampleGame.cs"], cliOpts)).Code);

        // 6. Missing base+selectors, --assets-only + --assembly, unmatched asset, and missing assembly all fail closed.
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--out", Path.Combine(_tempRoot, "b5.icpak")], cliOpts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--out", Path.Combine(_tempRoot, "b6.icpak"), "--assets-only", "--assembly", "Demo.Game.dll"], cliOpts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--out", Path.Combine(_tempRoot, "b7.icpak"), "--asset", "Assets/does-not-exist.txt"], cliOpts)).Code);
        Assert.NotEqual(0, (await RunCliAsync(["patch", projDir, "--out", Path.Combine(_tempRoot, "b8.icpak"), "--name", "Demo", "--assembly", "Missing.dll"], cliOpts)).Code);

        // 7. Explicit --delete wins over overlapping --asset / --assembly even while files still exist on disk.
        var overlapPack = Path.Combine(_tempRoot, "sel-overlap-del.icpak");
        var (rc7, _, err7) = await RunCliAsync(
            [
                "patch", projDir, "--base", release, "--out", overlapPack, "--timestamp", "8000", "--name", "Demo",
                "--asset", "Assets/UI/", "--delete", "Assets/UI/icon.txt",
                "--assembly", "Demo.Game.dll", "--assembly", "Demo.Shared.dll", "--delete", "Demo.Shared.dll",
            ],
            cliOpts);
        Assert.Equal(0, rc7);
        Assert.Equal(string.Empty, err7);
        using (var opened = OpenedContentPack.Open(overlapPack))
        {
            Assert.DoesNotContain("Assets/UI/icon.txt", opened.Toc.Assets.Keys);
            Assert.Contains("Assets/UI/hud.txt", opened.Toc.Assets.Keys);
            Assert.Equal(["Demo.Game.dll"], opened.Toc.Assemblies!.Keys.ToArray());
            Assert.Contains("Assets/UI/icon.txt", opened.Toc.Deleted!);
            Assert.Contains("Demo.Shared.dll", opened.Toc.Deleted!);
        }
        var mergedDir = Path.Combine(_tempRoot, "merged-overlap");
        Directory.CreateDirectory(mergedDir);
        File.Copy(release, Path.Combine(mergedDir, "base-5000.icpak"));
        File.Copy(overlapPack, Path.Combine(mergedDir, "patch-8000.icpak"));
        using (var set = ContentPackSet.OpenDirectory(mergedDir))
        {
            Assert.False(set.Index.ContainsAsset("Assets/UI/icon.txt"));
            Assert.True(set.Index.ContainsAsset("Assets/UI/hud.txt"));
            Assert.DoesNotContain("Demo.Shared.dll", (await set.Index.ReadAllAssembliesAsync()).Keys);
        }
    }

    private static readonly ContentRelease SplitRelease = new([], "1.0.0", CodeInPacks: true, Fonts: false, ContentPackLookup.Folder);

    /// <summary>Stands in for <c>dotnet</c>: what is compiled is one assembly and one program.</summary>
    private static async Task<PublishProcessResult> CompileAsync(string file, IReadOnlyList<string> args, string directory, CancellationToken ct)
    {
        var outDir = args[args.ToList().IndexOf("-o") + 1];
        Directory.CreateDirectory(outDir);
        await File.WriteAllBytesAsync(Path.Combine(outDir, args[0] == "build" ? "Demo.Game.dll" : OperatingSystem.IsWindows() ? "Demo.exe" : "Demo"), ReadSampleDll(typeof(PluginDefinition).Assembly), ct);
        return new PublishProcessResult(0, "ok", string.Empty);
    }

    private async Task<string> ReleaseAsync(string projDir, PublishTarget target, PublishProfile profile = PublishProfile.Aot, bool includeFonts = false) =>
        (await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = target,
            Profile = profile,
            IncludeFonts = includeFonts,
            OutDir = Path.Combine(_tempRoot, $"{Path.GetFileName(projDir)}-{target}-{profile}-{includeFonts}"),
            Name = "Demo",
            BuildTimestamp = 1_000L,
            NativeBuildDir = CreateFakeNativeDir(),
            RunProcess = CompileAsync,
        })).OutputDir;

    private async Task<(int Code, string Stdout)> PatchAsync(string projDir, string release, params string[] flags)
    {
        var (code, stdout, _) = await RunCliAsync(["patch", projDir, "--base", release, "--out", Path.Combine(_tempRoot, "patch-out"), "--name", "Demo", .. flags], new CliAppOptions { ProcessRunner = CompileAsync });
        return (code, stdout);
    }

    [Theory]
    [InlineData(PublishTarget.Desktop)]
    [InlineData(PublishTarget.Web)]
    public async Task AReleaseWithItsCodeInTheProgramTakesAssetsAlone(PublishTarget target)
    {
        var projDir = CreateProject($"compiled-{target}");
        var release = await ReleaseAsync(projDir, target);
        await File.WriteAllTextAsync(Path.Combine(projDir, "Assets", "msg.txt"), "hello-v2");

        foreach (var code in new string[][] { [], ["--assembly", "Demo.Game.dll"], ["--delete", "Demo.Shared.dll"] })
        {
            var refused = await PatchAsync(projDir, release, code);
            Assert.Equal(2, refused.Code);
            Assert.Contains("compiled into its program", refused.Stdout);
            Assert.Contains("Publish the Game again", refused.Stdout);
        }

        var (patched, stdout) = await PatchAsync(projDir, release, "--assets-only");
        Assert.True(patched == 0, stdout);
        var written = Directory.GetFiles(Path.Combine(_tempRoot, "patch-out"));
        Assert.Equal(target == PublishTarget.Web ? 2 : 1, written.Length);
        var content = Path.Combine(release, AssetManifest.ContentDirName);
        foreach (var file in written) File.Copy(file, Path.Combine(content, Path.GetFileName(file)), overwrite: true);
        if (target == PublishTarget.Web)
        {
            // A page finds no pack but those that are listed.
            Assert.Equal(
                ["base-1000.icpak", Path.GetFileName(JsonNode.Parse(stdout)!["packPath"]!.GetValue<string>())],
                ContentPack.ParsePackIndex(await File.ReadAllTextAsync(Path.Combine(content, ContentPack.IndexFileName))));
        }
        using var packs = ContentPackSet.OpenDirectory(content);
        Assert.Equal("hello-v2", Encoding.UTF8.GetString(await packs.Index.ReadAssetAsync("Assets/msg.txt")));
    }

    [Fact]
    public async Task ReleasesOfAnotherEngineTakeAssetsButNoCode()
    {
        var projDir = CreateProject("engine");
        var release = await ReleaseAsync(projDir, PublishTarget.Desktop, PublishProfile.Split);
        var content = Path.Combine(release, AssetManifest.ContentDirName);
        ContentRelease made;
        using (var packs = ContentPackSet.OpenDirectory(content)) made = packs.MergedManifest.Release!;
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(content, "base-1000.icpak"), new()
        {
            BuildTimestamp = 1_000L,
            Assets = new Dictionary<string, byte[]>(),
            Release = made with { Engine = "0.0.1-other" },
        });

        var (code, stdout) = await PatchAsync(projDir, release);
        Assert.Equal(2, code);
        Assert.Contains("has version 0.0.1-other of the engine", stdout);
        Assert.Contains("--assets-only", stdout);
        Assert.Equal(0, (await PatchAsync(projDir, release, "--assets-only")).Code);
    }

    [Fact]
    public async Task AMobileProjectTakesNoPatch()
    {
        var projDir = CreateProject("phone");

        var (code, stdout) = await PatchAsync(projDir, await ReleaseAsync(projDir, PublishTarget.Android), "--assets-only");

        Assert.Equal(2, code);
        Assert.Contains("opens only the Content Pack it was built with", stdout);
    }

    [Fact]
    public async Task APatchThatBeginsToDrawTextNeedsAReleaseWithFonts()
    {
        var projDir = CreateProject("text");
        var (without, with) = (await ReleaseAsync(projDir, PublishTarget.Desktop, PublishProfile.Split), await ReleaseAsync(projDir, PublishTarget.Desktop, PublishProfile.Split, includeFonts: true));
        await File.AppendAllTextAsync(Path.Combine(projDir, "Src", "SampleGame.cs"), "\npublic static class Words { public const string From = nameof(ScreenPrinter); }\n");

        var (code, stdout) = await PatchAsync(projDir, without);
        Assert.Equal(2, code);
        Assert.Contains("has no fonts", stdout);

        Assert.Equal(0, (await PatchAsync(projDir, with)).Code);
        // The text of the code that is there already is no matter of a patch without code.
        Assert.Equal(0, (await PatchAsync(projDir, without, "--assets-only")).Code);
    }

    [Theory]
    [InlineData("--assembly", "Demo.Game.dll")]
    [InlineData("--delete", "Demo.Shared.dll")]
    public async Task AGameForSeveralPlayersTakesItsCodeWhole(string flag, string assembly)
    {
        var projDir = CreateProject("several");
        await File.AppendAllTextAsync(Path.Combine(projDir, "project.icicle"), "\n[plugins.\"icicle.net\"]\n");

        var (code, stdout) = await PatchAsync(projDir, await ReleaseAsync(projDir, PublishTarget.Desktop, PublishProfile.Split), flag, assembly);

        Assert.Equal(2, code);
        Assert.Contains("the same code", stdout);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunCliAsync(string[] args, CliAppOptions opts)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, new CliIo(stdout, stderr), opts);
        return (code, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Two who play together have to have the same game, one on the desktop and one in a browser, each published on its own.</summary>
    [Fact]
    public async Task AGameForSeveralPlayersIsTheSameBuildWhereverItIsPublishedUntilItIsChanged()
    {
        var projDir = CreateProject("together");
        var manifest = Path.Combine(projDir, "project.icicle");
        var alone = await File.ReadAllTextAsync(manifest);
        var together = alone + "\n[plugins.\"icicle.net\"]\n";
        await File.WriteAllTextAsync(manifest, together);
        var script = Path.Combine(projDir, "Src", "SampleGame.cs");
        var source = (await File.ReadAllTextAsync(script)).ReplaceLineEndings("\n");
        var native = CreateFakeNativeDir();
        var time = 1_796_507_438_000L;
        PublishProcessRunner runner = async (_, args, _, ct) =>
        {
            var outDir = args[args.ToList().IndexOf("-o") + 1];
            Directory.CreateDirectory(outDir);
            await File.WriteAllBytesAsync(Path.Combine(outDir, "Demo.Game.dll"), ReadSampleDll(typeof(PluginDefinition).Assembly), ct);
            await File.WriteAllBytesAsync(Path.Combine(outDir, OperatingSystem.IsWindows() ? "Demo.exe" : "Demo"), [0x7f, 0x45, 0x4c, 0x46], ct);
            return new PublishProcessResult(0, "ok", string.Empty);
        };
        static string? BuildIn(string bundle)
        {
            using var packs = ContentPackSet.OpenDirectory(Path.Combine(bundle, AssetManifest.ContentDirName));
            return packs.Index.GameBuild;
        }
        async Task<string> PublishAsync(PublishTarget target, PublishProfile profile) => (await Publish.PublishProjectAsync(new PublishProjectOptions
        {
            ProjectDir = projDir,
            Target = target,
            Profile = profile,
            OutDir = Path.Combine(_tempRoot, $"out-{++time}"),
            Name = "Demo",
            BuildTimestamp = time,
            NativeBuildDir = native,
            RunProcess = runner,
        })).OutputDir;

        var desktop = BuildIn(await PublishAsync(PublishTarget.Desktop, PublishProfile.Aot));
        Assert.Matches("^[0-9a-f]{16}$", desktop);
        // Checked out on Windows a line has another end.
        await File.WriteAllTextAsync(script, source.ReplaceLineEndings("\r\n"));
        var web = await PublishAsync(PublishTarget.Web, PublishProfile.Aot);
        Assert.Equal(desktop, BuildIn(web));
        Assert.True(File.Exists(Path.Combine(web, "icicle-net.js")));
        var split = await PublishAsync(PublishTarget.Desktop, PublishProfile.Split);
        Assert.Equal(desktop, BuildIn(split));

        await File.WriteAllTextAsync(script, source + "// A line more.\n");
        var changed = BuildIn(await PublishAsync(PublishTarget.Web, PublishProfile.Aot));
        Assert.NotEqual(desktop, changed);
        // A patch brings a release to where a new one is.
        var patch = Path.Combine(split, AssetManifest.ContentDirName, $"patch-{++time}.icpak");
        var (code, stdout, _) = await RunCliAsync(["patch", projDir, "--base", split, "--out", patch, "--timestamp", $"{time}"], new CliAppOptions { ProcessRunner = runner });
        Assert.True(code == 0, stdout);
        Assert.Equal(changed, BuildIn(split));

        await File.WriteAllTextAsync(script, source);
        await File.WriteAllTextAsync(Path.Combine(projDir, "Assets", "msg.txt"), "hello-v2");
        Assert.NotEqual(desktop, BuildIn(await PublishAsync(PublishTarget.Web, PublishProfile.Aot)));

        await File.WriteAllTextAsync(manifest, alone);
        web = await PublishAsync(PublishTarget.Web, PublishProfile.Aot);
        Assert.Null(BuildIn(web));
        Assert.False(File.Exists(Path.Combine(web, "icicle-net.js")));
    }

    [Fact]
    public async Task AGameForSeveralPlayersIsWarnedOfMathematicsThatDiffersBetweenTheirMachines()
    {
        var projDir = CreateProject("sine");
        await File.WriteAllTextAsync(Path.Combine(projDir, "Src", "SampleGame.cs"), """
            using Icicle.Core;
            public static class SampleGame
            {
                public static float Swing(float time) => MathF.Sin(time);
                public static IPlugin CreatePlugin() => new PluginDefinition("game.sample");
            }
            """);
        async Task<string> LogAsync()
        {
            var log = new StringWriter();
            await CliApp.RunAsync(["run", projDir, "--frames", "1"], new CliIo(TextWriter.Null, log));
            return log.ToString();
        }
        Assert.DoesNotContain("MathF.Sin", await LogAsync());
        await File.AppendAllTextAsync(Path.Combine(projDir, "project.icicle"), "\n[plugins.\"icicle.net\"]\n");
        Assert.Contains("MathF.Sin gives other last bits on another machine, so the Worlds of two players differ; use SimMath.Sin", await LogAsync());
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
        foreach (var lib in new[] { "wgpu_native", "icicle_desktop", "icicle_text", "icicle_jolt" })
            File.WriteAllBytes(Path.Combine(dir, Publish.SharedLibFileName(lib)), NativeLibraryFixture.Library());
        return dir;
    }

    private string CreateProject(string name)
    {
        var root = TestProject.WriteWithIds(Path.Combine(_tempRoot, name));
        File.WriteAllText(Path.Combine(root, "Assets", "unchanged.txt"), "same-forever");
        File.WriteAllText(Path.Combine(root, "Assets", "msg.txt"), "hello-v1");
        File.WriteAllText(Path.Combine(root, "Assets", "old.txt"), "remove-me");
        return root;
    }
}
