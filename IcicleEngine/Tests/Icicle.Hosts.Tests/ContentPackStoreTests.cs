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

    internal static byte[] CompileAssembly(string assemblyName, string source)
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

    private static EcsSettings? LaunchEcs(params string[] args) =>
        PublishedGameFlags.Parse(CliFlagParser.ParseArgs(args, PublishedGame.Flags)).Ecs;

    [Fact]
    public async Task PublishedThreadsRespectPlayerFileAndLaunchOverrides()
    {
        var storage = new NativeStorage(_tempRoot);
        Assert.Equal(new EcsSettings(), await PublishedGame.ResolveEcsAsync(null, _tempRoot, storage));
        var saved = new EcsSettings(ExecutorMode.Parallel, 2);
        await saved.SaveAsync(storage);
        Assert.Equal(saved, await PublishedGame.ResolveEcsAsync(null, _tempRoot, new NativeStorage(_tempRoot)));
        var path = Path.Combine(_tempRoot, "runtime.toml");
        await File.WriteAllTextAsync(path, "[ecs]\nexecutor = \"single\"");
        Assert.Equal(ExecutorMode.Single, (await PublishedGame.ResolveEcsAsync(null, _tempRoot, storage)).Mode);
        Assert.Equal(new EcsSettings(ExecutorMode.Parallel, 4),
            await PublishedGame.ResolveEcsAsync(LaunchEcs("--threads", "4"), _tempRoot, storage));
        Assert.Equal(new EcsSettings(), await PublishedGame.ResolveEcsAsync(LaunchEcs("--executor", "auto"), _tempRoot, storage));
        await File.WriteAllTextAsync(path, "executor = \"parallel\"\nworkers = 3");
        Assert.Equal(new EcsSettings(ExecutorMode.Parallel, 3), await PublishedGame.ResolveEcsAsync(null, _tempRoot, storage));
        File.Delete(path);
        Assert.Equal(saved, await PublishedGame.ResolveEcsAsync(null, _tempRoot, storage));
        await new EcsSettings().SaveAsync(storage);
        Assert.Equal(new EcsSettings(), await PublishedGame.ResolveEcsAsync(null, _tempRoot, storage));
        Assert.Equal(new EcsSettings(), EcsSettings.Parse("[ecs]\nexecutor = \"auto\"\nworkers = 0"));
    }

    [Fact]
    public void PublishedLaunchFlagsPickTheExecutorAndRefuseBadCounts()
    {
        Assert.Null(LaunchEcs());
        Assert.Equal(new EcsSettings(ExecutorMode.Auto, 1), LaunchEcs("--threads", "1"));
        Assert.Equal(new EcsSettings(ExecutorMode.Parallel, 2), LaunchEcs("--threads", "2"));
        Assert.Equal(new EcsSettings(ExecutorMode.Single), LaunchEcs("--executor", "single"));
        foreach (var bad in new[] { new[] { "--threads", "257" }, ["--threads", "0"], ["--executor", "bogus"], ["--executor", "single", "--threads", "2"] })
            Assert.Equal(IcicleErrorCodes.InvalidInput, Assert.Throws<IcicleError>(() => LaunchEcs(bad)).Code);
    }

    [Fact]
    public async Task PublishedThreadsReportUnreadableFileUnlessOverridden()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "runtime.toml"));
        var storage = new MemoryStorage();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await PublishedGame.ResolveEcsAsync(null, _tempRoot, storage));
        Assert.Equal(new EcsSettings(ExecutorMode.Single),
            await PublishedGame.ResolveEcsAsync(LaunchEcs("--executor", "single"), _tempRoot, storage));
    }

    [Theory]
    [InlineData("executor = \"unknown\"")]
    [InlineData("workers = -1")]
    [InlineData("workers = 2147483647")]
    [InlineData("workers = 1.5")]
    [InlineData("workers = [4]")]
    [InlineData("worker = 3")]
    [InlineData("executor = \"single\"\nworkers = 2")]
    public async Task PublishedThreadsRejectInvalidOverrides(string contents)
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "runtime.toml"), contents);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await PublishedGame.ResolveEcsAsync(null, _tempRoot, new MemoryStorage()));
    }

    [Fact]
    public async Task MobileInstallerKeepsPreviousContentOnAbortedOrCorruptUpgrade()
    {
        const string pack = "content/base-4.icpak";
        const string project = "format = \"icicle.project@2\"\ngame = \"icicle.script:Src/Game.cs\"\nassets = \"Assets\"\ncode = \"Src\"\n";
        var file = Path.Combine(_tempRoot, "base-4.icpak");
        await ContentPackStore.WritePackAtomicAsync(file, new()
        {
            BuildTimestamp = 4, Assets = new Dictionary<string, byte[]> { ["Assets/msg.txt"] = "old"u8.ToArray() },
        });
        var data = await File.ReadAllBytesAsync(file);
        var cache = Path.Combine(_tempRoot, "cache");
        Stream Open(string path) => new MemoryStream(path == pack ? data : Encoding.UTF8.GetBytes(project));
        var root = await MobileContent.InstallAsync(cache, pack, Open);
        Assert.Equal(root, await MobileContent.InstallAsync(cache, pack, Open));
        var digest = Path.GetFileName(root)["content-".Length..];
        Assert.Equal(root, await MobileContent.InstallAsync(cache, pack,
            _ => throw new InvalidOperationException("A warm start should use the verified cache."), expectedDigest: digest));
        await File.WriteAllBytesAsync(Path.Combine(root, pack), [1, 2, 3]);
        Assert.Equal(root, await MobileContent.InstallAsync(cache, pack, Open, expectedDigest: digest));
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(root, pack)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MobileContent.InstallAsync(cache, pack, Open, expectedDigest: new string('0', 64)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            MobileContent.InstallAsync(cache, pack, Open, expectedDigest: "../cache"));
        await using (var game = new MobileGame())
        {
            await game.StartAsync(root, Path.Combine(_tempRoot, "storage"), new PluginDefinition("test.empty"), [], default);
            Assert.NotNull(game.App);
            Assert.Equal("parallel", game.App.ExecutorKind);
            Assert.Equal(Math.Max(1, Environment.ProcessorCount - 2), game.App.Threads);
            Assert.Equal("old", Encoding.UTF8.GetString(await game.App.Host.Files!.ReadAsync("Assets/msg.txt")));
            await new EcsSettings(ExecutorMode.Single).SaveAsync(game.App.World.GetObjectResource<IHostStorage>(CoreResources.Storage)!);
            Assert.Equal("parallel", game.App.ExecutorKind);
        }
        await using (var next = new MobileGame())
        {
            await next.StartAsync(root, Path.Combine(_tempRoot, "storage"), new PluginDefinition("test.empty"), [], default);
            Assert.Equal("single", next.App!.ExecutorKind);
        }
        data[^1] ^= 0xff;
        await Assert.ThrowsAsync<InvalidDataException>(() => MobileContent.InstallAsync(cache, pack, Open));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MobileContent.InstallAsync(cache, pack, Open, cts.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => MobileContent.InstallAsync(cache, "../base-4.icpak", Open));
        using var bundle = await ContentPackStore.OpenPackBundleAsync(root, new PluginDefinition("mobile.test"));
        await bundle.VerifyAllFilesCrc32Async();
        Assert.Equal("old", Encoding.UTF8.GetString(await bundle.PrimarySource.ReadAsync("msg.txt")));
        Assert.Single(Directory.GetDirectories(cache));
    }


    [Fact]
    public async Task MultiTimestampPacksOverrideAssetsScenesAndAssembliesAndRejectDuplicates()
    {
        var dllV1 = CompileAssembly("Demo.Game", """
            using Icicle.Core;
            namespace Demo;
            public static class Entry { public static IPlugin CreatePlugin() => new PluginDefinition("game-v1"); }
            """);
        var dllV2 = CompileAssembly("Demo.Game", """
            using Icicle.Core;
            namespace Demo;
            public static class Entry { public static IPlugin CreatePlugin() => new PluginDefinition("game-v2"); }
            """);
        var dllV3 = CompileAssembly("Demo.Game", """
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
        const long ts3 = 9_223_372_036_854_775_806L;

        var basePackPath = Path.Combine(contentDir, $"base-{ts1}.icpak");
        await ContentPackStore.WritePackAtomicAsync(basePackPath, new ContentPackWriteRequest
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

        // Open base pack only (both split and static pack bundle share OpenedContentBundle).
        using (var open1 = await ContentPackStore.OpenSplitBundleAsync(bundleDir))
        {
            Assert.Equal(ts1, open1.HighestBuildTimestamp);
            Assert.Equal("game-v1", open1.Game.Name);
            Assert.Equal("hello-v1", Encoding.UTF8.GetString(await open1.PrimarySource.ReadAsync("msg.txt")));
            Assert.Equal("scene-v1", (await open1.ReadSceneAsync())!["name"]?.GetValue<string>());
        }
        using (var staticOpen = await ContentPackStore.OpenPackBundleAsync(bundleDir, new PluginDefinition("static-game")))
        {
            Assert.Equal("static-game", staticOpen.Game.Name);
            Assert.Equal("hello-v1", Encoding.UTF8.GetString(await staticOpen.PrimarySource.ReadAsync("msg.txt")));
        }

        // Drop patch packs ts2 and ts3 into content/ — highest 64-bit timestamp wins.
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(contentDir, $"patch-{ts2}.icpak"), new ContentPackWriteRequest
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
        });

        await ContentPackStore.WritePackAtomicAsync(Path.Combine(contentDir, $"patch-{ts3}.icpak"), new ContentPackWriteRequest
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
        });

        using (var open3 = await ContentPackStore.OpenSplitBundleAsync(bundleDir))
        {
            Assert.Equal([ts1, ts2, ts3], open3.LoadedBuildTimestamps);
            Assert.Equal(ts3, open3.HighestBuildTimestamp);
            Assert.Equal("game-v3", open3.Game.Name);
            Assert.Equal("hello-v3", Encoding.UTF8.GetString(await open3.PrimarySource.ReadAsync("msg.txt")));
            Assert.Equal("hello-v3", Encoding.UTF8.GetString(await open3.HostFiles.ReadAsync("Assets/msg.txt")));
            Assert.Equal(["Scenes/main.scene", "msg.txt"], await open3.HostFiles.ListAsync("Assets"));
            Assert.Equal("scene-v2", (await open3.ReadSceneAsync())!["name"]?.GetValue<string>());
            await Assert.ThrowsAsync<NotFoundError>(() => open3.PrimarySource.ReadAsync("old.txt"));
            await Assert.ThrowsAsync<NotFoundError>(() => open3.HostFiles.ReadAsync("Assets/old.txt"));
            await Assert.ThrowsAsync<NotSupportedException>(() => open3.HostFiles.WriteAsync("Assets/new.txt", new byte[1]));
            await open3.VerifyAllFilesCrc32Async();
        }

        // Duplicate build timestamp inside content/ fails closed.
        var dupPath = Path.Combine(contentDir, $"dup-{ts2}.icpak");
        await ContentPackStore.WritePackAtomicAsync(dupPath, new ContentPackWriteRequest
        {
            BuildTimestamp = ts2,
            Assets = new Dictionary<string, byte[]>(),
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => ContentPackStore.OpenSplitBundleAsync(bundleDir));
        File.Delete(dupPath);

        // Out-of-bounds ReadSliceAsync fails closed (0-based relative to PayloadOffset).
        using (var direct = OpenedContentPack.Open(basePackPath))
        {
            await direct.VerifyFileCrc32Async();
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                direct.ReadSliceAsync(new ContentPackSlice(direct.Header.PayloadLength, 16)));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                direct.ReadSliceAsync(new ContentPackSlice(-1, 4)));
        }

        // OpenPath supports bundle root, content directory, and single .icpak file.
        using (var fromRoot = ContentPackSet.OpenPath(bundleDir))
            Assert.Equal([ts1, ts2, ts3], fromRoot.BuildTimestamps);
        using (var fromFile = ContentPackSet.OpenPath(basePackPath))
            Assert.Equal([ts1], fromFile.BuildTimestamps);

        // NativeHost.WriteImageAsync still writes PNG output when Host.Files is read-only ContentPackHostFiles.
        using (var packSet = ContentPackSet.OpenDirectory(contentDir))
        {
            var host = new NativeHost(new NativeHostOptions { Root = bundleDir, Files = packSet.CreateHostFiles() });
            var shot = Path.Combine(_tempRoot, "shot.png");
            await host.WriteImageAsync(shot, new RgbaImage(1, 1, [255, 0, 0, 255]));
            Assert.True(File.Exists(shot));
        }

        // Flipping a payload byte in an overridden base pack leaves lazy header mount and winning read unaffected,
        // while streaming VerifyAllFilesCrc32Async fails closed.
        var baseBytes = await File.ReadAllBytesAsync(basePackPath);
        using (var before = OpenedContentPack.Open(basePackPath))
            baseBytes[before.Header.PayloadOffset] ^= 0xFF;
        await File.WriteAllBytesAsync(basePackPath, baseBytes);
        using (var afterCorrupt = await ContentPackStore.OpenSplitBundleAsync(bundleDir))
        {
            Assert.Equal("hello-v3", Encoding.UTF8.GetString(await afterCorrupt.HostFiles.ReadAsync("Assets/msg.txt")));
            await Assert.ThrowsAsync<InvalidDataException>(() => afterCorrupt.VerifyAllFilesCrc32Async());
        }
    }

    [Fact]
    public async Task CorruptAssemblyImageThrowsBadImageFormat()
    {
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

        await Assert.ThrowsAsync<BadImageFormatException>(() => ContentPackStore.OpenSplitBundleAsync(badBundle));
    }

    [Fact]
    public async Task BakedLaunchReadsMergedIndexThroughBothAssetStoreAndHostFiles()
    {
        var projDir = Path.Combine(_tempRoot, "baked-game");
        var contentDir = Path.Combine(projDir, AssetManifest.ContentDirName);
        Directory.CreateDirectory(contentDir);
        await File.WriteAllTextAsync(Path.Combine(projDir, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            assets = "Assets"
            code = "Src"
            """);
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(contentDir, "base-1000.icpak"), new ContentPackWriteRequest
        {
            BuildTimestamp = 1000L,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/data.txt"] = "old-value"u8.ToArray(),
                ["Assets/gone.txt"] = "removed"u8.ToArray(),
            },
        });
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(contentDir, "patch-2000.icpak"), new ContentPackWriteRequest
        {
            BuildTimestamp = 2000L,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/data.txt"] = "new-value"u8.ToArray(),
            },
            Deleted = ["Assets/gone.txt"],
        });

        string? fromHostFiles = null;
        string? fromAssets = null;
        IReadOnlyList<string>? listed = null;
        var isPackHostFiles = false;
        var game = new PluginDefinition(
            "test.lazy",
            start: async (ctx, _, ct) =>
            {
                isPackHostFiles = ctx.Host.Files is ContentPackHostFiles;
                listed = await ctx.Host.Files!.ListAsync("Assets", ct);
                fromHostFiles = Encoding.UTF8.GetString(await ctx.Host.Files.ReadAsync("Assets/data.txt", ct));
                fromAssets = Encoding.UTF8.GetString(await AssetStore.Of(ctx.World)!.ReadFileAsync("Assets/data.txt", ct));
                await Assert.ThrowsAsync<NotFoundError>(() => ctx.Host.Files!.ReadAsync("Assets/gone.txt", ct));
            });

        await using var started = await OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = projDir,
            GamePlugin = game,
            Baked = true,
        });
        Assert.True(isPackHostFiles);
        Assert.Equal(["data.txt"], listed);
        Assert.Equal("new-value", fromHostFiles);
        Assert.Equal("new-value", fromAssets);
    }

    [Fact]
    public async Task LaunchDisposesPackSetOnCanceledStartAndExcludedContentAndAppHostClearsKeptFiles()
    {
        var projDir = Path.Combine(_tempRoot, "lifecycle-baked");
        var contentDir = Path.Combine(projDir, AssetManifest.ContentDirName);
        Directory.CreateDirectory(contentDir);
        await File.WriteAllTextAsync(Path.Combine(projDir, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            assets = "Assets"
            code = "Src"
            """);
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(contentDir, "base-1000.icpak"), new ContentPackWriteRequest
        {
            BuildTimestamp = 1000L,
            Assets = new Dictionary<string, byte[]> { ["Assets/data.txt"] = "payload"u8.ToArray() },
        });

        // 1. Canceled StartAsync before icicle.content starts must dispose packSet.
        using var cts = new CancellationTokenSource();
        IHostFiles? canceledFiles = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = projDir,
            GamePlugin = new PluginDefinition("test.noop"),
            Baked = true,
            WrapHost = h =>
            {
                canceledFiles = h.Files;
                cts.Cancel();
                return h;
            },
        }, cts.Token));
        Assert.IsType<ContentPackHostFiles>(canceledFiles);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => canceledFiles!.ReadAsync("Assets/data.txt"));

        // 2. Excluding icicle.content via Without must not attach or leak ContentPackHostFiles or OS file handles.
        IHostFiles? excludedFiles = null;
        await using (var excluded = await OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = projDir,
            GamePlugin = new PluginDefinition("test.noop"),
            Baked = true,
            Without = [ContentDirectoryPlugin.PluginName],
            WrapHost = h => { excludedFiles = h.Files; return h; },
        }))
        {
            Assert.IsNotType<ContentPackHostFiles>(excludedFiles);
        }
        if (OperatingSystem.IsLinux() && Directory.Exists("/proc/self/fd"))
        {
            var packFile = Path.GetFullPath(Path.Combine(contentDir, "base-1000.icpak"));
            var leaked = Directory.EnumerateFileSystemEntries("/proc/self/fd").Any(fd =>
            {
                try { return string.Equals(File.ResolveLinkTarget(fd, false)?.FullName, packFile, StringComparison.Ordinal); }
                catch { return false; }
            });
            Assert.False(leaked, "SafeFileHandle for base-1000.icpak leaked when icicle.content was excluded.");
        }

        // 3. NativeAppHost switching projects must not carry over an initial custom Files instance.
        var looseProj = Path.Combine(_tempRoot, "lifecycle-loose");
        Directory.CreateDirectory(Path.Combine(looseProj, "Assets"));
        Directory.CreateDirectory(Path.Combine(looseProj, "Src"));
        await File.WriteAllTextAsync(Path.Combine(looseProj, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            assets = "Assets"
            code = "Src"
            """);
        await File.WriteAllTextAsync(Path.Combine(looseProj, "Src", "Game.cs"), """
            using Icicle.Core;
            public static class Game { public static IPlugin CreatePlugin() => new PluginDefinition("test.loose"); }
            """);
        using var initialSet = ContentPackSet.OpenDirectory(contentDir);
        var initialFiles = initialSet.CreateHostFiles();
        IHostFiles? latestFiles = null;
        await using var appHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = new AppLaunchInputs
            {
                Files = initialFiles,
                WrapHost = h => { latestFiles = h.Files; return h; },
            },
        });
        await appHost.OpenProjectAsync(looseProj);
        Assert.NotNull(latestFiles);
        Assert.NotSame(initialFiles, latestFiles);
    }

    [Fact]
    public async Task LaunchBakedFalseForcesLooseAssetsAndAppHostOpenedProjectsPickTheirPacks()
    {
        var proj = Path.Combine(_tempRoot, "baked-choice");
        var contentDir = Path.Combine(proj, AssetManifest.ContentDirName);
        Directory.CreateDirectory(Path.Combine(proj, "Assets"));
        Directory.CreateDirectory(Path.Combine(proj, "Src"));
        Directory.CreateDirectory(contentDir);
        await File.WriteAllTextAsync(Path.Combine(proj, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            assets = "Assets"
            code = "Src"
            """);
        await File.WriteAllTextAsync(Path.Combine(proj, "Src", "Game.cs"), """
            using Icicle.Core;
            public static class Game { public static IPlugin CreatePlugin() => new PluginDefinition("test.choice"); }
            """);
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(contentDir, "base-1000.icpak"), new ContentPackWriteRequest
        {
            BuildTimestamp = 1000L,
            Assets = new Dictionary<string, byte[]> { ["Assets/data.txt"] = "payload"u8.ToArray() },
        });

        async Task<bool> BakedWith(bool? baked)
        {
            IHostFiles? files = null;
            await using var started = await OpenedLaunch.StartAsync(new AppLaunchInputs
            {
                GamePath = proj,
                GamePlugin = new PluginDefinition("test.noop"),
                Baked = baked,
                WrapHost = h => { files = h.Files; return h; },
            });
            return files is ContentPackHostFiles;
        }

        Assert.True(await BakedWith(null));
        Assert.True(await BakedWith(true));
        Assert.False(await BakedWith(false));

        // A Project opened later picks its own packs, whatever the first launch forced.
        await using var appHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = new AppLaunchInputs { Baked = false },
        });
        await appHost.OpenProjectAsync(proj);
        Assert.True(appHost.Project!.Baked);
    }

    [Fact]
    public async Task LaunchEnforcesBakedWithoutPackagedScenesAndDestroysBorrowedGpu()
    {
        // 1. Baked = true rejects an unbaked source-only Project before loading the Game.
        var looseProj = Path.Combine(_tempRoot, "require-baked-loose");
        Directory.CreateDirectory(Path.Combine(looseProj, "Assets"));
        Directory.CreateDirectory(Path.Combine(looseProj, "Src"));
        await File.WriteAllTextAsync(Path.Combine(looseProj, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            assets = "Assets"
            code = "Src"
            """);
        var bakedErr = await Assert.ThrowsAsync<IcicleError>(() => OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = looseProj,
            GamePlugin = new PluginDefinition("test.noop"),
            Baked = true,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, bakedErr.Code);
        Assert.Contains(".icpak", bakedErr.Message, StringComparison.Ordinal);

        // 2. Baked Project with a packaged Scene only inside .icpak (not on disk).
        var bakedProj = Path.Combine(_tempRoot, "unified-baked");
        var contentDir = Path.Combine(bakedProj, AssetManifest.ContentDirName);
        Directory.CreateDirectory(contentDir);
        await File.WriteAllTextAsync(Path.Combine(bakedProj, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            startScene = "icicle.scene:abcd123456"
            assets = "Assets"
            code = "Src"
            """);
        const string sceneToml = "format = \"icicle.scene@1\"\nentities = []\n";
        var packPath = Path.Combine(contentDir, "base-2000.icpak");
        await ContentPackStore.WritePackAtomicAsync(packPath, new ContentPackWriteRequest
        {
            BuildTimestamp = 2000L,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/main.scene"] = Encoding.UTF8.GetBytes(sceneToml),
                ["Assets/extra.scene"] = Encoding.UTF8.GetBytes(sceneToml),
            },
            Ids = new Dictionary<string, string>
            {
                ["Assets/main.scene"] = "abcd123456",
                ["Assets/extra.scene"] = "abcd234567",
            },
        });

        // 3. Without: ["icicle.content"] leaves the pack files out of Host.Files.
        IHostFiles? excludedLaunchFiles = null;
        await using (var excludedLaunch = await OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = bakedProj,
            GamePlugin = new PluginDefinition("test.noop"),
            SceneDocument = new System.Text.Json.Nodes.JsonObject
            {
                ["format"] = "icicle.scene@1",
                ["entities"] = new System.Text.Json.Nodes.JsonArray(),
            },
            Baked = true,
            Without = [ContentDirectoryPlugin.PluginName],
            WrapHost = h => { excludedLaunchFiles = h.Files; return h; },
        }))
        {
            Assert.IsNotType<ContentPackHostFiles>(excludedLaunchFiles);
        }

        // 4. NativeAppHost host.create_app resolves baked Scene from ContentPackIndex and rejects unknown Scene.
        await using (var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = new AppLaunchInputs
            {
                GamePath = bakedProj,
                GamePlugin = new PluginDefinition("test.noop"),
                Baked = true,
            },
        }))
        {
            var client = new Icicle.Core.Protocol.ProtocolClient(host.Connect("main"));
            var created = await client.CallAsync("host.create_app", new System.Text.Json.Nodes.JsonObject
            {
                ["appId"] = "extra",
                ["mode"] = "play",
                ["scene"] = "Assets/extra.scene",
                ["paused"] = true,
            });
            Assert.Equal("extra", created?["appId"]?.GetValue<string>());

            await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("host.create_app", new System.Text.Json.Nodes.JsonObject
            {
                ["appId"] = "missing",
                ["mode"] = "play",
                ["scene"] = "Assets/nope.scene",
                ["paused"] = true,
            }));

            // host.project reuses cached baked project without reopening disk .icpak headers.
            var origPackBytes = await File.ReadAllBytesAsync(packPath);
            File.Delete(packPath);
            try
            {
                var projInfo = await client.CallAsync("host.project");
                Assert.True(projInfo?["baked"]?.GetValue<bool>());
                Assert.Equal("Assets/main.scene", projInfo?["startScene"]?.GetValue<string>());
            }
            finally
            {
                await File.WriteAllBytesAsync(packPath, origPackBytes);
            }
        }

        // 5. A baked Scene given as an absolute path (the run replay shape) loads, and the borrowed IGpuDevice is destroyed on disposal.
        var destroyed = 0;
        var lostTcs = new TaskCompletionSource<Icicle.Gpu.GpuDeviceLostInfo>();
        var fakeGpu = new NativeHostTests.FakeGpu(() => new NativeHostTests.FakeGpuDevice(lostTcs.Task, () => Interlocked.Increment(ref destroyed)));
        Func<Task<Icicle.Gpu.IGpuDevice>>? capturedFactory = null;
        await using (var started = await OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = bakedProj,
            GamePlugin = new PluginDefinition("test.noop"),
            Baked = true,
            ScenePath = Path.Combine(bakedProj, "Assets", "extra.scene"),
            Gpu = fakeGpu,
            WrapHost = h => { capturedFactory = h.GpuDevice; return h; },
        }))
        {
            Assert.NotNull(capturedFactory);
            _ = await capturedFactory!();
            Assert.Equal(0, Volatile.Read(ref destroyed));
        }
        Assert.Equal(1, Volatile.Read(ref destroyed));

        // 6. AssetMounts.CreateNativeFiles returns RootFs directly (no shallow pass-through).
        Assert.IsType<Icicle.IO.RootFs>(AssetMounts.CreateNativeFiles(bakedProj));

        // 7. An explicit Baked = true wins over an AssetsDir passed with it.
        IHostFiles? overrideFiles = null;
        await using (var bakedOverride = await OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = bakedProj,
            GamePlugin = new PluginDefinition("test.noop"),
            AssetsDir = Path.Combine(bakedProj, "Assets"),
            Baked = true,
            WrapHost = h => { overrideFiles = h.Files; return h; },
        }))
        {
            Assert.IsType<ContentPackHostFiles>(overrideFiles);
        }

        // 8. An aborted start destroys the borrowed IGpuDevice and keeps the start error when app.DisposeAsync throws.
        var abortDestroyed = 0;
        var abortGpu = new NativeHostTests.FakeGpu(() => new NativeHostTests.FakeGpuDevice(lostTcs.Task, () => Interlocked.Increment(ref abortDestroyed)));
        var badDisposePlugin = new PluginDefinition(
            "test.bad.dispose",
            start: async (ctx, _, _) => { _ = await ((Icicle.Render.IRenderHost)ctx.Host).SharedDeviceFactory!(); },
            dispose: static (_, _) => ValueTask.FromException(new InvalidOperationException("secondary dispose boom")));
        var abortErr = await Assert.ThrowsAsync<IcicleError>(() => OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = bakedProj,
            GamePlugin = badDisposePlugin,
            Baked = true,
            ScenePath = "Assets/missing.scene",
            Gpu = abortGpu,
        }));
        Assert.NotEqual("secondary dispose boom", abortErr.Message);
        Assert.Equal(1, Volatile.Read(ref abortDestroyed));
    }
}
