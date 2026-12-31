using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class IoTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    private string CreateTempDir(string prefix = "icicle-io-")
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Ignore best-effort cleanup errors in test teardown.
            }
        }
    }

    [Fact]
    public async Task TemplateCopiesGetIndependentPersistentStorageIds()
    {
        var root = CreateTempDir();
        var source = Directory.CreateDirectory(Path.Combine(root, "templates", "example")).FullName;
        var manifest = new ProjectManifest(ProjectManifest.CurrentFormat, "icicle.script:Src/Game.cs", "Assets", "Src",
            TestProject.StorageId, Settings: new JsonObject { ["lang"] = "zh" });
        File.WriteAllText(Path.Combine(source, "project.icicle"), ProjectManifestCodec.ToToml(manifest));
        async Task<string> Copy(string name)
        {
            var target = Path.Combine(root, name);
            await ProjectTemplateCopier.CopyProjectTemplateAsync(Path.Combine(root, "templates"), "example", target);
            var saved = ProjectManifestCodec.FromToml(File.ReadAllText(Path.Combine(target, "project.icicle")));
            Assert.Equal("zh", saved.Settings!["lang"]!.GetValue<string>());
            Assert.NotEqual(manifest.StorageId, saved.StorageId);
            return saved.StorageId;
        }
        Assert.NotEqual(await Copy("one"), await Copy("two"));
    }

    [Fact]
    public async Task WriteWholeAsyncCreatesMissingParentsAndWritesAtomicallyUnderConcurrency()
    {
        var dir = CreateTempDir("icicle-io-fs-");
        var target = Path.Combine(dir, "deep", "nested", "data.bin");
        var longBytes = new byte[512 << 10];
        Array.Fill(longBytes, (byte)'a');
        var shortBytes = new byte[128 << 10];
        Array.Fill(shortBytes, (byte)'b');

        for (var i = 0; i < 4; i++)
        {
            await Task.WhenAll(
                AtomicFile.WriteWholeAsync(target, longBytes),
                AtomicFile.WriteWholeAsync(target, shortBytes));
            var content = await File.ReadAllBytesAsync(target);
            Assert.True(content.AsSpan().SequenceEqual(longBytes) || content.AsSpan().SequenceEqual(shortBytes));
        }

        Assert.Equal(["data.bin"], new DirectoryInfo(Path.Combine(dir, "deep", "nested")).GetFiles().Select(f => f.Name).ToArray());
        Assert.True(AtomicFile.IsWriteTemp("data.bin.01234567-89ab-cdef-0123-456789abcdef.tmp"));
        Assert.True(AtomicFile.IsWriteTemp($"x.{Guid.NewGuid():D}.tmp"));
        Assert.False(AtomicFile.IsWriteTemp("data.bin"));
        Assert.False(AtomicFile.IsWriteTemp("data.bin.not-a-uuid.tmp"));
        Assert.False(AtomicFile.IsWriteTemp("data.bin.01234567-89AB-CDEF-0123-456789ABCDEF.tmp"));
    }

    [Fact]
    public async Task WriteWholeAsyncRemovesTempFileWhenMoveFails()
    {
        var dir = CreateTempDir("icicle-io-fs-");
        var targetAsDir = Path.Combine(dir, "occupied");
        Directory.CreateDirectory(targetAsDir);

        await Assert.ThrowsAnyAsync<Exception>(() => AtomicFile.WriteWholeAsync(targetAsDir, "payload"u8.ToArray()));
        Assert.Equal(["occupied"], new DirectoryInfo(dir).GetFileSystemInfos().Select(f => f.Name).ToArray());
    }

    [Fact]
    public async Task OfManyCreatesOfOneFileOnlyOneSucceedsAndNoStagingFileStays()
    {
        var dir = CreateTempDir("icicle-io-create-");
        var fs = new RootFs(dir);
        using var start = new Barrier(8);

        // Each round is one race.
        var winners = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Factory.StartNew(() =>
        {
            var won = new List<int>();
            for (var round = 0; round < 200; round++)
            {
                start.SignalAndWait();
                if (fs.CreateAsync($"sub/{round}.txt", Encoding.UTF8.GetBytes($"{i}")).GetAwaiter().GetResult()) won.Add(round);
            }
            return won;
        }, TaskCreationOptions.LongRunning)));

        Assert.Equal(Enumerable.Range(0, 200), winners.SelectMany(static w => w).Order());
        for (var i = 0; i < winners.Length; i++)
        {
            foreach (var round in winners[i]) Assert.Equal($"{i}", await File.ReadAllTextAsync(Path.Combine(dir, "sub", $"{round}.txt")));
        }
        Assert.Equal(200, Directory.GetFileSystemEntries(Path.Combine(dir, "sub")).Length);
        Assert.False(await fs.CreateAsync("sub", "a directory has the name"u8.ToArray()));
    }

    [Fact]
    public async Task CancelledStreamWriteLeavesTheOriginalFileAndCleansStaging()
    {
        var dir = CreateTempDir();
        var file = Path.Combine(dir, "content.icpak");
        await File.WriteAllTextAsync(file, "previous");
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicFile.WriteStreamAsync(
            file, async (stream, ct) =>
            {
                await stream.WriteAsync("next"u8.ToArray(), ct);
                cts.Cancel();
                return 4;
            }, cancellationToken: cts.Token));

        Assert.Equal("previous", await File.ReadAllTextAsync(file));
        Assert.Equal([file], Directory.GetFiles(dir));
    }

    [Fact]
    public async Task WriteStreamAsyncCommitsAndCleansTempFileOnFailure()
    {
        var dir = CreateTempDir("icicle-io-stream-");
        var target = Path.Combine(dir, "sub", "out.bin");

        var written = await AtomicFile.WriteStreamAsync(
            target,
            async (fs, ct) =>
            {
                await fs.WriteAsync("streamed"u8.ToArray(), ct);
                return 8;
            },
            flushToDisk: true);
        Assert.Equal(8, written);
        Assert.Equal("streamed", await File.ReadAllTextAsync(target));

        await Assert.ThrowsAsync<InvalidOperationException>(() => AtomicFile.WriteStreamAsync<int>(
            target,
            async (fs, ct) =>
            {
                await fs.WriteAsync("partial"u8.ToArray(), ct);
                throw new InvalidOperationException("abort");
            }));
        Assert.Equal("streamed", await File.ReadAllTextAsync(target));
        Assert.Equal(["out.bin"], new DirectoryInfo(Path.Combine(dir, "sub")).GetFiles().Select(static f => f.Name).ToArray());
    }

    [Fact]
    public async Task ProjectEditorFileReadsWritesAndRemovesIdempotently()
    {
        var project = CreateTempDir("icicle-io-editor-");
        var file = new ProjectEditorFile(project, "layout.toml");

        Assert.Null(await file.ReadAsync());
        await file.WriteAsync("version = 3\n");
        Assert.Equal("version = 3\n", await File.ReadAllTextAsync(Path.Combine(project, ".icicle", "editor", "layout.toml")));
        Assert.Equal("version = 3\n", await file.ReadAsync());

        await file.RemoveAsync();
        await file.RemoveAsync();
        Assert.Null(await file.ReadAsync());
    }

    [Fact]
    public async Task RootFsReadsWritesListsSortedForwardSlashPathsMovesAndPrunesEmptyDirs()
    {
        var root = CreateTempDir("icicle-io-rootfs-");
        var fs = new RootFs(root, new RootFsOptions(Label: "Asset Source root"));

        await fs.WriteAsync("z/b.txt", "b"u8.ToArray());
        await fs.WriteAsync("a.txt", "a"u8.ToArray());
        await fs.WriteAsync("m/sub/c.txt", "c"u8.ToArray());
        await fs.WriteAsync(".hidden/skip.txt", "x"u8.ToArray());
        await fs.WriteAsync("node_modules/pkg/skip.txt", "x"u8.ToArray());
        await fs.WriteAsync("bin/Debug/skip.dll", "x"u8.ToArray());
        await fs.WriteAsync("obj/Debug/skip.cache", "x"u8.ToArray());

        Assert.Equal("a", Encoding.UTF8.GetString(await fs.ReadAsync("a.txt")));
        Assert.Equal(["a.txt", "m/sub/c.txt", "z/b.txt"], await fs.ListAsync());
        Assert.Equal(["sub/c.txt"], await fs.ListAsync("m"));
        Assert.Empty(await fs.ListAsync("missing"));

        await fs.MoveAsync("m/sub/c.txt", "dest/c.txt");
        Assert.Equal(["a.txt", "dest/c.txt", "z/b.txt"], await fs.ListAsync());
        Assert.False(Directory.Exists(Path.Combine(root, "m")));

        var existsErr = await Assert.ThrowsAnyAsync<IOException>(() => fs.MoveAsync("a.txt", "dest/c.txt"));
        Assert.Contains("\"dest/c.txt\" already exists.", existsErr.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<NotFoundError>(() => fs.MoveAsync("missing.txt", "x.txt"));

        await fs.RemoveAsync("dest/c.txt");
        Assert.False(Directory.Exists(Path.Combine(root, "dest")));
        await Assert.ThrowsAsync<NotFoundError>(() => fs.RemoveAsync("dest/c.txt"));
        await Assert.ThrowsAsync<NotFoundError>(() => fs.ReadAsync("dest/c.txt"));

        Directory.CreateDirectory(Path.Combine(root, "folder"));
        var dirErr = await Assert.ThrowsAnyAsync<Exception>(() => fs.ReadAsync("folder"));
        Assert.IsNotType<NotFoundError>(dirErr);
    }

    // Of an Editor that is closing: it draws no more frames, so it runs nothing that is posted to it.
    private sealed class StoppedContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    [Fact]
    public async Task AFileIsWrittenWholeThoughTheThreadThatAskedForItRunsNothingMore()
    {
        var dir = CreateTempDir("icicle-io-stopped-");
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new StoppedContext());
        Task[] writes;
        try { writes = [.. Enumerable.Range(0, 50).Select(i => AtomicFile.WriteWholeAsync(Path.Combine(dir, $"{i}.toml"), "text"u8.ToArray()))]; }
        finally { SynchronizationContext.SetSynchronizationContext(before); }

        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(50, Directory.GetFiles(dir, "*.toml").Length);
    }

    [Fact]
    public async Task AMoveNeverReplacesAFileThatAppearsMeanwhile()
    {
        var dir = CreateTempDir("icicle-io-move-");
        var fs = new RootFs(dir);
        const int Rounds = 2000;
        for (var round = 0; round < Rounds; round++) await fs.WriteAsync($"from/{round}.txt", "moved"u8.ToArray());
        Directory.CreateDirectory(Path.Combine(dir, "to"));
        using var start = new Barrier(2);

        // Each round is one race for a name between a move and another program that makes a file.
        Task<List<int>> Racing(Action<int> take) => Task.Factory.StartNew(() =>
        {
            var won = new List<int>();
            for (var round = 0; round < Rounds; round++)
            {
                start.SignalAndWait();
                try
                {
                    take(round);
                    won.Add(round);
                }
                catch (IOException) { }
            }
            return won;
        }, TaskCreationOptions.LongRunning);
        var moving = Racing(round => fs.MoveAsync($"from/{round}.txt", $"to/{round}.txt").GetAwaiter().GetResult());
        var making = Racing(round =>
        {
            using var made = new FileStream(Path.Combine(dir, "to", $"{round}.txt"), FileMode.CreateNew, FileAccess.Write);
            made.Write("made"u8);
        });
        var (moved, others) = (await moving, await making);

        Assert.Equal(Enumerable.Range(0, Rounds), moved.Concat(others).Order());
        foreach (var round in others)
        {
            Assert.Equal("made", await File.ReadAllTextAsync(Path.Combine(dir, "to", $"{round}.txt")));
            Assert.Equal("moved", await File.ReadAllTextAsync(Path.Combine(dir, "from", $"{round}.txt")));
        }
        foreach (var round in moved) Assert.Equal("moved", await File.ReadAllTextAsync(Path.Combine(dir, "to", $"{round}.txt")));
    }

    [Fact]
    public async Task RootFsStopsPruningAtPruneStop()
    {
        var root = CreateTempDir("icicle-io-prune-");
        var assets = Path.Combine(root, "content", "assets");
        var fs = new RootFs(root, new RootFsOptions(PruneStop: () => [assets]));

        await fs.WriteAsync("content/assets/models/a.png", new byte[] { 1 });
        await fs.WriteAsync("content/assets/models/b.png", new byte[] { 2 });
        await fs.RemoveAsync("content/assets/models/a.png");
        await fs.MoveAsync("content/assets/models/b.png", "b.png");

        Assert.True(Directory.Exists(assets));
        Assert.Empty(Directory.GetFileSystemEntries(assets));
    }

    [Fact]
    public async Task RootFsRejectsRootItselfAndPathTraversal()
    {
        var baseDir = CreateTempDir("icicle-io-escape-");
        var root = Path.Combine(baseDir, "root");
        var outsideDir = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllTextAsync(Path.Combine(outsideDir, "secret.txt"), "keep");
        await File.WriteAllTextAsync(Path.Combine(root, "inside.txt"), "ok");

        var siblingPrefix = Path.Combine(baseDir, "root-evil");
        Directory.CreateDirectory(siblingPrefix);
        await File.WriteAllTextAsync(Path.Combine(siblingPrefix, "secret.txt"), "evil");

        Directory.CreateDirectory(Path.Combine(root, "sub"));
        var fs = new RootFs(root, new RootFsOptions(Label: "Project root"));
        Assert.Equal(["inside.txt"], await fs.ListAsync());

        string[] escaped =
        [
            "",
            ".",
            "../outside/secret.txt",
            "sub/../../outside/secret.txt",
            Path.Combine(outsideDir, "secret.txt"),
            "../root-evil/secret.txt",
        ];

        foreach (var path in escaped)
        {
            var r = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fs.ReadAsync(path));
            Assert.Contains("outside the Project root", r.Message, StringComparison.Ordinal);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fs.WriteAsync(path, new byte[] { 9 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fs.MoveAsync(path, "target.txt"));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fs.MoveAsync("inside.txt", path));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fs.RemoveAsync(path));
        }

        foreach (var dir in new[] { "..", outsideDir })
        {
            var err = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => fs.ListAsync(dir));
            Assert.Contains("outside the Project root", err.Message, StringComparison.Ordinal);
        }

        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(outsideDir, "secret.txt")));
        Assert.Equal("ok", await File.ReadAllTextAsync(Path.Combine(root, "inside.txt")));
    }

    [Fact]
    public async Task RootFsWorksWhenRootDoesNotExistYet()
    {
        var baseDir = CreateTempDir("icicle-io-newroot-");
        var root = Path.Combine(baseDir, "not-yet");
        var fs = new RootFs(root);

        Assert.Empty(await fs.ListAsync());
        await Assert.ThrowsAsync<NotFoundError>(() => fs.ReadAsync("a.txt"));
        await fs.WriteAsync("a.txt", "hi"u8.ToArray());
        Assert.Equal("hi", Encoding.UTF8.GetString(await fs.ReadAsync("a.txt")));
    }

    [Fact]
    public async Task AssetIdScannerFindsUpdatesSkipsExcludedDirsAndRespectsHeadCache()
    {
        var dir = CreateTempDir("icicle-io-scan-");
        Task Write(string rel, string text) =>
            AtomicFile.WriteWholeAsync(Path.Combine(dir, rel), Encoding.UTF8.GetBytes(text));

        Assert.Empty(new AssetIdScanner(Path.Combine(dir, "gone")).Scan([".scene"]));

        await Write("a.scene", "id = \"aaaa1aaaaa\"\nformat = \"icicle.scene@1\"\n");
        await Write("m/hero.glb", "glTF");
        await Write("m/hero.glb.import", "id = \"hera1aaaaa\"\n");
        await Write("m/bare.glb.import", "sdfResolution = 0\n");
        await Write("src/Game.cs.uid", "id = \"game1aaaaa\"\n");
        await Write("a.note", "id = \"nate1aaaaa\"\n");
        await Write("a.level", "id = \"gate1aaaaa\"\n");
        await Write(".icicle/b.scene", "id = \"bbbb1aaaaa\"\n");
        await Write("node_modules/p/c.scene", "id = \"cccc1aaaaa\"\n");
        await Write("bin/Debug/d.scene", "id = \"dddd1aaaaa\"\n");
        await Write("obj/Debug/e.scene", "id = \"eeee1aaaaa\"\n");

        var scanner = new AssetIdScanner(dir);
        Assert.Contains(("a.level", "gate1aaaaa"), scanner.Scan([".scene", ".level"]));
        Assert.Equal(
            [("a.scene", "aaaa1aaaaa"), ("m/hero.glb", "hera1aaaaa"), ("src/Game.cs", "game1aaaaa")],
            scanner.Scan([".scene"]));

        // Restricted subdirectory scanner only visits listed roots.
        var scoped = new AssetIdScanner(dir, ["m"]);
        Assert.Equal([("m/hero.glb", "hera1aaaaa")], scoped.Scan([".scene"]));

        // Same-size overwrite with preserved (mtime, ctime, size) hits the head cache without re-reading.
        var scenePath = Path.Combine(dir, "a.scene");
        var originalMtime = File.GetLastWriteTimeUtc(scenePath);
        await File.WriteAllBytesAsync(scenePath, Encoding.UTF8.GetBytes("id = \"aaaa2aaaaa\"\nformat = \"icicle.scene@1\"\n"));
        File.SetLastWriteTimeUtc(scenePath, originalMtime);
        Assert.Contains(("a.scene", "aaaa1aaaaa"), scanner.Scan([".scene"]));

        // Bumping mtime invalidates the cached head and surfaces the updated id.
        File.SetLastWriteTimeUtc(scenePath, originalMtime.AddSeconds(2));
        await Write("m/bare.glb.import", "id = \"bare1aaaaa\"\nsdfResolution = 0\n");
        File.Delete(Path.Combine(dir, "m", "hero.glb.import"));

        Assert.Equal(
            [("a.scene", "aaaa2aaaaa"), ("m/bare.glb", "bare1aaaaa"), ("src/Game.cs", "game1aaaaa")],
            scanner.Scan([".scene"]));
    }

    [Fact]
    public async Task AssetIdScannerReadsFullFilePastLongCommentsOrTruncatedFirstIdLine()
    {
        var dir = CreateTempDir("icicle-io-scan-comments-");
        var comments = string.Concat(Enumerable.Repeat($"# {new string('é', 60)}\n", 50));
        await File.WriteAllTextAsync(
            Path.Combine(dir, "a.scene"),
            $"\uFEFF{comments}id = \"aaaa1aaaaa\"\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await File.WriteAllTextAsync(
            Path.Combine(dir, "b.scene"),
            $"{comments}title = \"b\"\nid = \"bbbb1aaaaa\"\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Craft a comment header so `id = "cccc1aaaaa"` is split right across the 4096-byte head limit.
        var padLen = AssetId.HeadBytes - 6 - 3; // "# " + pad + "\n" + "id = \"" => crosses 4096 inside id line
        var splitHeader = $"# {new string('x', padLen)}\nid = \"cccc1aaaaa\"\n";
        await File.WriteAllTextAsync(
            Path.Combine(dir, "c.scene"),
            splitHeader,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var found = new AssetIdScanner(dir).Scan([".scene"]);
        Assert.Equal([("a.scene", "aaaa1aaaaa"), ("c.scene", "cccc1aaaaa")], found);
    }

    [Fact]
    public async Task AssetIdScannerStaysLinearOnLongCrlfCommentHeadersWithoutId()
    {
        var dir = CreateTempDir("icicle-io-scan-crlf-");
        var comments = string.Concat(Enumerable.Repeat("# c\r\n", 40));
        var body = string.Concat(Enumerable.Repeat("a = 1\r\n", AssetId.HeadBytes / 7));
        await File.WriteAllTextAsync(Path.Combine(dir, "a.scene"), $"{comments}[x]\r\n{body}");

        var found = await Task.Run(() => new AssetIdScanner(dir).Scan([".scene"]))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(found);
    }

    private static void ReplaceFile(string path, string text)
    {
        var temp = path + ".edit";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    [Fact]
    public void UserConfigPathsResolvesPlatformDirectoriesAndSystemLanguages()
    {
        Assert.Equal("/cfg", UserConfigPaths.UserConfigDir(new Dictionary<string, string?> { ["ICICLE_CONFIG_DIR"] = "/cfg" }, OSPlatform.Linux, "/home/u"));
        Assert.Equal(Path.Combine("/home/u", ".config", "icicle"), UserConfigPaths.UserConfigDir(new Dictionary<string, string?>(), OSPlatform.Linux, "/home/u"));
        Assert.Equal(Path.Combine("/xdg", "icicle"), UserConfigPaths.UserConfigDir(new Dictionary<string, string?> { ["XDG_CONFIG_HOME"] = "/xdg" }, OSPlatform.Linux, "/home/u"));
        Assert.Equal(Path.Combine("/Users/u", "Library", "Application Support", "icicle"), UserConfigPaths.UserConfigDir(new Dictionary<string, string?>(), OSPlatform.OSX, "/Users/u"));
        Assert.Equal(Path.Combine("C:\\Users\\u\\AppData\\Roaming", "icicle"), UserConfigPaths.UserConfigDir(new Dictionary<string, string?> { ["APPDATA"] = "C:\\Users\\u\\AppData\\Roaming" }, OSPlatform.Windows, "C:\\Users\\u"));
        Assert.Equal(Path.Combine("C:\\Users\\u", "AppData", "Roaming", "icicle"), UserConfigPaths.UserConfigDir(new Dictionary<string, string?>(), OSPlatform.Windows, "C:\\Users\\u"));
        Assert.Equal(Path.Combine("/cfg", "editor", "themes"), UserConfigPaths.UserThemesDir("/cfg"));

        var ui = new CultureInfo("en-US");
        var langs = UserConfigPaths.SystemLanguages(
            new Dictionary<string, string?>
            {
                ["LANGUAGE"] = "zh_CN:en_GB",
                ["LC_ALL"] = "",
                ["LC_MESSAGES"] = "C.UTF-8",
                ["LANG"] = "de_DE.UTF-8@euro",
            },
            ui);
        Assert.Equal(["zh-CN", "en-GB", "de-DE", "en-US"], langs);

        var onlyRuntime = UserConfigPaths.SystemLanguages(
            new Dictionary<string, string?> { ["LC_ALL"] = "POSIX", ["LANG"] = "C" },
            ui);
        Assert.Equal(["en-US"], onlyRuntime);
    }

    [Fact]
    public async Task UserPreferenceStoreSerializesWritesPreservesOtherKeysAndProtectsCorruptToml()
    {
        var dir = CreateTempDir("icicle-io-prefs-");
        var store = new UserPreferenceStore(dir);

        Assert.Empty(await store.ReadSettingsAsync());
        Assert.True(await store.WriteSettingAsync("appearance", "theme", JsonValue.Create("basalt")));

        var file = Path.Combine(dir, "editor", "settings.toml");
        await File.AppendAllTextAsync(file, "\n[keymap]\nprofile = \"mine\"\n");

        var results = await Task.WhenAll(
            store.WriteSettingAsync("appearance", "density", JsonValue.Create("compact")),
            store.WriteSettingAsync("appearance", "uiScale", JsonValue.Create(1.25)));
        Assert.All(results, Assert.True);

        var loaded = await new UserPreferenceStore(dir).ReadSettingsAsync();
        Assert.Equal("basalt", loaded["appearance"]?["theme"]?.GetValue<string>());
        Assert.Equal("compact", loaded["appearance"]?["density"]?.GetValue<string>());
        Assert.Equal(1.25, loaded["appearance"]?["uiScale"]?.GetValue<double>());
        Assert.Equal("mine", loaded["keymap"]?["profile"]?.GetValue<string>());

        // Writing null removes the key.
        Assert.True(await store.WriteSettingAsync("bindings", "edit.redo", new JsonArray("Ctrl+Shift+Z"), PreferenceFile.Keymap));
        Assert.True(await store.WriteSettingAsync("bindings", "scene.save", new JsonArray(), PreferenceFile.Keymap));
        Assert.True(await store.WriteSettingAsync("bindings", "edit.redo", null, PreferenceFile.Keymap));
        var keymap = await store.ReadSettingsAsync(PreferenceFile.Keymap);
        Assert.Null(keymap["bindings"]?["edit.redo"]);
        Assert.NotNull(keymap["bindings"]?["scene.save"]);

        // An empty layouts.toml reads as no saved layouts and is written over like an absent one.
        await File.WriteAllTextAsync(Path.Combine(dir, "editor", "layouts.toml"), " \n\t\n");
        Assert.Empty(await store.ReadSettingsAsync(PreferenceFile.Layouts));

        // Layouts with spaces and dots in key names round-trip cleanly.
        var layout = new JsonObject { ["version"] = 3, ["root"] = new JsonObject { ["kind"] = "group" } };
        Assert.True(await store.WriteSettingAsync("layouts", "My v1.2 layout", layout, PreferenceFile.Layouts));
        var layouts = await store.ReadSettingsAsync(PreferenceFile.Layouts);
        Assert.Equal(3L, layouts["layouts"]?["My v1.2 layout"]?["version"]?.GetValue<long>());

        // Array of tables writes [[projects]] entries for recent.toml.
        var recentDoc = new JsonObject
        {
            ["projects"] = new JsonArray(
                new JsonObject { ["path"] = "/games/a", ["opened"] = "2026-11-29T10:00:00.000Z" },
                new JsonObject { ["path"] = "/games/b", ["opened"] = "2026-11-28T10:00:00.000Z" }),
        };
        await store.WriteSettingsAsync(recentDoc, PreferenceFile.Recent);
        var recentRaw = await File.ReadAllTextAsync(Path.Combine(dir, "editor", "recent.toml"));
        Assert.Equal(2, recentRaw.Split('\n').Count(line => line == "[[projects]]"));
        var readRecent = await store.ReadSettingsAsync(PreferenceFile.Recent);
        Assert.Equal("/games/b", readRecent["projects"]?[1]?["path"]?.GetValue<string>());
        await store.WriteSettingsAsync(new JsonObject { ["projects"] = new JsonArray() }, PreferenceFile.Recent);
        Assert.Empty((JsonArray) (await store.ReadSettingsAsync(PreferenceFile.Recent))["projects"]!);

        // Corrupt TOML fails the read and WriteSettingAsync returns false without overwriting hand edits.
        const string broken = "[appearance\ntheme = \"basalt\"\n";
        await File.WriteAllTextAsync(file, broken);
        await Assert.ThrowsAsync<TomlSyntaxError>(() => store.ReadSettingsAsync());
        Assert.False(await store.WriteSettingAsync("appearance", "theme", JsonValue.Create("glacier-light")));
        Assert.Equal(broken, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task UserPreferenceStoreManagesThemesAndWatchesWithDebounceAndEchoSuppression()
    {
        var dir = CreateTempDir("icicle-io-watch-");
        var store = new UserPreferenceStore(dir);

        Assert.Empty(await store.ListThemesAsync());
        var themePath = await store.WriteThemeAsync("fjord", "mode = \"dark\"\n");
        Assert.Equal(Path.Combine(dir, "editor", "themes", "fjord.toml"), themePath);
        await File.WriteAllTextAsync(Path.Combine(dir, "editor", "themes", "notes.txt"), "ignore");
        var themes = await store.ListThemesAsync();
        Assert.Equal([new UserThemeFileText("fjord", themePath, "mode = \"dark\"\n")], themes);
        await store.DeleteThemeAsync("fjord");
        await store.DeleteThemeAsync("fjord");
        Assert.Empty(await store.ListThemesAsync());

        await store.WriteSettingAsync("appearance", "theme", JsonValue.Create("basalt"));
        var edits = 0;
        using (var sub = store.Watch(() => Interlocked.Increment(ref edits)))
        {
            var settingsFile = Path.Combine(dir, "editor", "settings.toml");
            // Two back-to-back hand saves, each replacing the file whole the way editors save, land inside one
            // debounce window; an async in-place rewrite could be split across windows by a slow thread pool.
            ReplaceFile(settingsFile, "[appearance]\nlanguage = \"zh-CN\"\n");
            ReplaceFile(settingsFile, "[appearance]\nlanguage = \"zh-CN\"\ntheme = \"basalt\"\n");
            await WaitUntilAsync(() => Volatile.Read(ref edits) == 1);

            // Store's own write and unwatched history.toml must not fire the listener.
            await store.WriteSettingAsync("appearance", "density", JsonValue.Create("compact"));
            await store.WriteSettingAsync("palette", "recent", new JsonArray("view.theme"), PreferenceFile.History);
            await File.WriteAllTextAsync(Path.Combine(dir, "editor", "history.toml"), "[palette]\nrecent = []\n");
            await Task.Delay(250);
            Assert.Equal(1, Volatile.Read(ref edits));

            // Hand edits to keymap.toml, layouts.toml, and theme files trigger once after debounce.
            await File.WriteAllTextAsync(Path.Combine(dir, "editor", "keymap.toml"), "[bindings]\n\"palette.open\" = [\"F3\"]\n");
            await WaitUntilAsync(() => Volatile.Read(ref edits) == 2);

            await File.WriteAllTextAsync(Path.Combine(dir, "editor", "layouts.toml"), "[layouts]\n");
            await WaitUntilAsync(() => Volatile.Read(ref edits) == 3);

            await store.WriteThemeAsync("aurora", "contrast = 1\n");
            await WaitUntilAsync(() => Volatile.Read(ref edits) == 4);

            sub.Dispose();
            await File.WriteAllTextAsync(settingsFile, "");
            await Task.Delay(250);
            Assert.Equal(4, Volatile.Read(ref edits));
        }
    }

    [Fact]
    public void UserPreferenceStoreWatchThrowsIOExceptionWhenAFolderCannotBeWatched()
    {
        if (!OperatingSystem.IsLinux() || string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            return;

        var dir = CreateTempDir("icicle-io-watch-perm-");
        var themes = UserConfigPaths.UserThemesDir(dir);
        Directory.CreateDirectory(themes);
        File.SetUnixFileMode(themes, UnixFileMode.None);
        try
        {
            var store = new UserPreferenceStore(dir);
            var ex = Assert.IsType<IOException>(Assert.ThrowsAny<Exception>(() => store.Watch(() => { })));
            Assert.Contains(themes, ex.Message, StringComparison.Ordinal);
            Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
        }
        finally
        {
            File.SetUnixFileMode(themes, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task UserPreferenceStoreWatchDoesNotNotifyForItsOwnWriteThatLandsWhileAWatchCheckReadsTheFile()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var dir = CreateTempDir("icicle-io-watch-race-");
        var store = new UserPreferenceStore(dir);
        var edits = 0;
        using var sub = store.Watch(() => Interlocked.Increment(ref edits));

        // settings.toml starts as a FIFO, so the debounced check blocks reading it until the test writes the
        // external text; the store's own write lands in between.
        var settings = Path.Combine(dir, "editor", "settings.toml");
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", [settings]))
            await mkfifo.WaitForExitAsync();
        var gate = await Task.Run(() => new FileStream(settings, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            .WaitAsync(TimeSpan.FromSeconds(5));

        var write = store.WriteSettingsAsync(new JsonObject { ["appearance"] = new JsonObject { ["theme"] = "basalt" } }, PreferenceFile.Settings);
        await Task.WhenAny(write, Task.Delay(500));
        gate.Write(Encoding.UTF8.GetBytes("[appearance]\ntheme = \"glacier\"\n"));
        gate.Dispose();
        await write.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => Volatile.Read(ref edits) >= 1);

        // Rewriting the store's own text unchanged is not an edit.
        await Task.Delay(250);
        await File.WriteAllTextAsync(settings, await File.ReadAllTextAsync(settings));
        await Task.Delay(400);
        Assert.Equal(1, Volatile.Read(ref edits));
    }

    private sealed class StubInspectionHandler(
        IReadOnlyList<ListedApp> apps,
        Func<string?, string, Task<RpcDispatchResult>> rpc) : ILocalInspectionHandler
    {
        public IReadOnlyList<ListedApp> GetApps() => apps;

        public Task<RpcDispatchResult> DispatchRpcAsync(string? appId, string body, CancellationToken cancellationToken = default) =>
            rpc(appId, body);
    }

    private sealed class OneByteAtATimeStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= data.Length || count <= 0) return 0;
            buffer[offset] = data[_offset++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= data.Length || buffer.IsEmpty) return ValueTask.FromResult(0);
            buffer.Span[0] = data[_offset++];
            return ValueTask.FromResult(1);
        }
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("localhost:15710", true)]
    [InlineData("LOCALHOST:80", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.1:4100", true)]
    [InlineData("[::1]", true)]
    [InlineData("[::1]:5173", true)]
    [InlineData("app.localhost", true)]
    [InlineData("sub.app.localhost:5173", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("evil.example", false)]
    [InlineData("evil.example:80", false)]
    [InlineData("localhost.evil.com", false)]
    [InlineData("evil-localhost", false)]
    [InlineData(".localhost", false)]
    [InlineData("127.0.0.2", false)]
    [InlineData("evil.com@localhost", false)]
    [InlineData("localhost/path", false)]
    [InlineData("localhost?x=1", false)]
    public void LocalInspectionHttpValidatesHostHeaders(string? host, bool expected)
    {
        Assert.Equal(expected, LocalInspectionHttp.IsLocalHost(host));
    }

    [Fact]
    public async Task LocalInspectionHttpRoutesRequestsEnforcesOriginAndDecodesChunkedUtf8()
    {
        var seen = new List<(string? AppId, string Body)>();
        var handler = new StubInspectionHandler(
            [new ListedApp("main", "inst-1"), new ListedApp("editor", "inst-2", "editor")],
            (appId, body) =>
            {
                seen.Add((appId, body));
                if (appId == "missing")
                {
                    return Task.FromResult(RpcDispatchResult.Error(
                        404,
                        -32001,
                        IcicleErrorCodes.UnknownName,
                        "No App \"missing\".",
                        ["main"]));
                }
                if (body == "notify")
                    return Task.FromResult(RpcDispatchResult.Ok(null));
                return Task.FromResult(RpcDispatchResult.Ok($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":\"{appId ?? "default"}\"}}"));
            });

        static LocalHttpRequest Req(string method, string url, string? host = "127.0.0.1:15710", string? origin = null, Stream? body = null) =>
            new(method, url, host, origin, body ?? Stream.Null);

        var apps = await LocalInspectionHttp.HandleAsync(Req("GET", "/__icicle/apps"), handler);
        Assert.Equal(200, apps.StatusCode);
        Assert.Equal("application/json", apps.ContentType);
        var appsJson = (JsonArray)JsonNode.Parse(apps.Body!)!;
        Assert.Equal("main", appsJson[0]?["appId"]?.GetValue<string>());
        Assert.Null(((JsonObject)appsJson[0]!)["role"]);
        Assert.False(((JsonObject)appsJson[0]!).ContainsKey("role"));
        Assert.Equal("editor", appsJson[1]?["role"]?.GetValue<string>());

        var badAppsMethod = await LocalInspectionHttp.HandleAsync(Req("POST", "/__icicle/apps"), handler);
        Assert.Equal(405, badAppsMethod.StatusCode);
        Assert.Equal("Use GET.", JsonNode.Parse(badAppsMethod.Body!)!["error"]?.GetValue<string>());

        var badRpcMethod = await LocalInspectionHttp.HandleAsync(Req("GET", "/__icicle/rpc"), handler);
        Assert.Equal(405, badRpcMethod.StatusCode);
        Assert.Equal("POST a JSON-RPC message.", JsonNode.Parse(badRpcMethod.Body!)!["error"]?.GetValue<string>());

        var badHost = await LocalInspectionHttp.HandleAsync(Req("POST", "/__icicle/rpc", host: "evil.example:80"), handler);
        Assert.Equal(403, badHost.StatusCode);
        Assert.Equal("application/json", badHost.ContentType);

        foreach (var badOrigin in new[] { "https://evil.example", "null", "", "file:///etc/passwd" })
        {
            var denied = await LocalInspectionHttp.HandleAsync(Req("POST", "/__icicle/rpc", origin: badOrigin), handler);
            Assert.Equal(403, denied.StatusCode);
        }

        foreach (var goodOrigin in new[] { "http://localhost:5173", "https://127.0.0.1:5173", "http://[::1]:5173", "http://app.localhost:5173" })
        {
            var allowed = await LocalInspectionHttp.HandleAsync(Req("POST", "/__icicle/rpc/main", origin: goodOrigin, body: new MemoryStream("{}"u8.ToArray())), handler);
            Assert.Equal(200, allowed.StatusCode);
        }

        var notify = await LocalInspectionHttp.HandleAsync(Req("POST", "/__icicle/rpc?x=1", body: new MemoryStream("notify"u8.ToArray())), handler);
        Assert.Equal(204, notify.StatusCode);
        Assert.Null(notify.Body);

        var missing = await LocalInspectionHttp.HandleAsync(Req("POST", "/__icicle/rpc/missing", body: new MemoryStream("{}"u8.ToArray())), handler);
        Assert.Equal(404, missing.StatusCode);
        var errObj = JsonNode.Parse(missing.Body!)!;
        Assert.Equal("2.0", errObj["jsonrpc"]?.GetValue<string>());
        Assert.Null(errObj["id"]);
        Assert.Equal(-32001, errObj["error"]?["code"]?.GetValue<int>());
        Assert.Equal("No App \"missing\".", errObj["error"]?["message"]?.GetValue<string>());
        Assert.Equal("icicle.unknown_name", errObj["error"]?["data"]?["kind"]?.GetValue<string>());
        Assert.Equal("main", errObj["error"]?["data"]?["candidates"]?[0]?.GetValue<string>());

        var notFound = await LocalInspectionHttp.HandleAsync(Req("POST", "/other"), handler);
        Assert.Equal(404, notFound.StatusCode);
        Assert.Equal("Not found; POST to /__icicle/rpc.", JsonNode.Parse(notFound.Body!)!["error"]?.GetValue<string>());

        var deepRpc = await LocalInspectionHttp.HandleAsync(Req("POST", "/__icicle/rpc/a/b"), handler);
        Assert.Equal(404, deepRpc.StatusCode);

        var passthrough = await LocalInspectionHttp.HandleAsync(Req("GET", "/index.html"), handler, allowPassthrough: true);
        Assert.False(passthrough.Handled);

        // Multi-byte UTF-8 split 1 byte per read chunk decodes without replacement characters.
        const string utf8Payload = "{\"text\":\"你好世界😀🚀中文\"}";
        await using var splitStream = new OneByteAtATimeStream(Encoding.UTF8.GetBytes(utf8Payload));
        var utf8Res = await LocalInspectionHttp.HandleAsync(Req("POST", "/__icicle/rpc", body: splitStream), handler);
        Assert.Equal(200, utf8Res.StatusCode);
        Assert.Equal(utf8Payload, seen[^1].Body);
        Assert.DoesNotContain('\uFFFD', seen[^1].Body);

        var largestLimit = await LocalInspectionHttp.HandleAsync(
            Req("POST", "/__icicle/rpc", body: new MemoryStream("{}"u8.ToArray())), handler, maxBodyBytes: int.MaxValue);
        Assert.Equal(200, largestLimit.StatusCode);

        // Request bodies exceeding maxBodyBytes are rejected with 413 without calling the handler.
        Assert.Equal(16 * 1024 * 1024, LocalInspectionHttp.DefaultMaxRequestBodyBytes);
        var seenCount = seen.Count;
        var exact = await LocalInspectionHttp.HandleAsync(
            Req("POST", "/__icicle/rpc", body: new MemoryStream(new byte[16])),
            handler,
            maxBodyBytes: 16);
        Assert.Equal(200, exact.StatusCode);
        Assert.Equal(seenCount + 1, seen.Count);

        var tooBig = await LocalInspectionHttp.HandleAsync(
            Req("POST", "/__icicle/rpc", body: new OneByteAtATimeStream(new byte[17])),
            handler,
            maxBodyBytes: 16);
        Assert.Equal(413, tooBig.StatusCode);
        Assert.Equal("application/json", tooBig.ContentType);
        Assert.Equal(seenCount + 1, seen.Count);
    }

    [Fact]
    public async Task LocalInspectionHttpAdaptsHttpListenerContextEndToEnd()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var listener = new HttpListener();
        var prefix = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        var handler = new StubInspectionHandler(
            [new ListedApp("main", "inst-live", "game")],
            (appId, body) => Task.FromResult(RpcDispatchResult.Ok($"{{\"app\":\"{appId ?? "default"}\",\"len\":{body.Length}}}")));

        var nextCalls = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                var ctx = await listener.GetContextAsync().WaitAsync(cts.Token);
                await LocalInspectionHttp.HandleAsync(
                    ctx,
                    handler,
                    next: async () =>
                    {
                        Interlocked.Increment(ref nextCalls);
                        ctx.Response.StatusCode = 200;
                        var bytes = "passed"u8.ToArray();
                        await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token);
                        ctx.Response.Close();
                    },
                    cancellationToken: cts.Token);
            }
        }, cts.Token);

        using var client = new HttpClient { BaseAddress = new Uri(prefix) };
        var appsRes = await client.GetAsync("/__icicle/apps", cts.Token);
        Assert.Equal(HttpStatusCode.OK, appsRes.StatusCode);
        Assert.Contains("inst-live", await appsRes.Content.ReadAsStringAsync(cts.Token), StringComparison.Ordinal);

        using var badOriginReq = new HttpRequestMessage(HttpMethod.Post, "/__icicle/rpc")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        badOriginReq.Headers.Add("Origin", "https://evil.example");
        var badOriginRes = await client.SendAsync(badOriginReq, cts.Token);
        Assert.Equal(HttpStatusCode.Forbidden, badOriginRes.StatusCode);

        var passRes = await client.GetAsync("/index.html", cts.Token);
        Assert.Equal(HttpStatusCode.OK, passRes.StatusCode);
        Assert.Equal("passed", await passRes.Content.ReadAsStringAsync(cts.Token));
        Assert.Equal(1, Volatile.Read(ref nextCalls));

        await serverTask;
    }

    [Fact]
    public async Task EndpointCleanupUsesOnlySuccessfullyPublishedUrls()
    {
        var root = CreateTempDir();
        var file = Path.Combine(root, EndpointFile.EndpointFileName);
        const string oldUrl = "http://127.0.0.1:4100";
        const string newUrl = "http://127.0.0.1:4101";
        await using var owner = EndpointFileHandle.Create(root);
        await owner.WriteAsync(oldUrl, ["edit"]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            owner.WriteAsync(newUrl, ["main"], new CancellationToken(true)));
        await owner.CloseAsync();
        Assert.False(File.Exists(file));

        await using var other = EndpointFileHandle.Create(root);
        await other.WriteAsync(newUrl, ["edit"]);
        await using var cancelled = EndpointFileHandle.Create(root);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelled.WriteAsync(newUrl, ["main"], new CancellationToken(true)));
        await cancelled.CloseAsync();
        Assert.Equal(newUrl, await EndpointFileHandle.EndpointUrlAsync("auto", root));
    }

    [Fact]
    public async Task EndpointFileHandleWritesAtomicallyProtectsOtherServersAndHandlesErrors()
    {
        var root = CreateTempDir("icicle-io-endpoint-");
        var file = Path.Combine(root, EndpointFile.EndpointFileName);
        var url = "http://127.0.0.1:4100/__icicle/rpc";

        var handle = EndpointFileHandle.Create(root);
        var first = handle.WriteAsync(url, ["edit"]);
        var second = handle.WriteAsync(url, ["edit", "play"]);
        await Task.WhenAll(first, second);

        var parsed = EndpointFile.Parse(await File.ReadAllTextAsync(file));
        Assert.Equal(EndpointFile.CurrentFormat, parsed.Format);
        Assert.Equal(url, parsed.Url);
        Assert.Equal(["edit", "play"], parsed.Apps);

        await handle.CloseAsync();
        Assert.False(File.Exists(file));

        // Write after close does not recreate the file.
        await handle.WriteAsync(url, ["main"]);
        Assert.False(File.Exists(file));

        // Closing an older handle leaves a newer server's endpoint file intact.
        var h1 = EndpointFileHandle.Create(root);
        var h2 = EndpointFileHandle.Create(root);
        await h1.WriteAsync("http://127.0.0.1:4101/__icicle/rpc", ["main"]);
        await h2.WriteAsync("http://127.0.0.1:4102/__icicle/rpc", ["main"]);
        await h1.CloseAsync();
        Assert.Equal("http://127.0.0.1:4102/__icicle/rpc", EndpointFile.Parse(await File.ReadAllTextAsync(file)).Url);
        await h2.CloseAsync();
        Assert.False(File.Exists(file));

        // Closing tolerates unused handle, missing file, and corrupt JSON without deleting foreign text.
        await EndpointFileHandle.Create(root).CloseAsync();
        foreach (var content in new[] { "{not-json", "", "null", "42" })
        {
            var h = EndpointFileHandle.Create(root);
            await h.WriteAsync("http://127.0.0.1:4103/__icicle/rpc", ["main"]);
            await File.WriteAllTextAsync(file, content);
            await h.CloseAsync();
            Assert.Equal(content, await File.ReadAllTextAsync(file));
        }

        var missing = EndpointFileHandle.Create(root);
        await missing.WriteAsync("http://127.0.0.1:4104/__icicle/rpc", ["main"]);
        File.Delete(file);
        await missing.CloseAsync();

        // OnError captures write failures without throwing.
        var badRoot = CreateTempDir("icicle-io-endpoint-err-");
        Directory.CreateDirectory(Path.Combine(badRoot, EndpointFile.EndpointFileName));
        var errors = new List<Exception>();
        var errHandle = EndpointFileHandle.Create(badRoot, new EndpointFileOptions(OnError: errors.Add));
        await errHandle.WriteAsync("http://127.0.0.1:4105/__icicle/rpc", ["main"]);
        Assert.Single(errors);
        await errHandle.CloseAsync();
    }

    [Fact]
    public async Task EndpointUrlResolvesAutoAndRejectsMissingOrInvalidEndpointFiles()
    {
        var root = CreateTempDir("icicle-io-epurl-");
        Assert.Equal("http://127.0.0.1:15710/__icicle/rpc", await EndpointFileHandle.EndpointUrlAsync("http://127.0.0.1:15710/__icicle/rpc", root));
        Assert.Equal("automatic", await EndpointFileHandle.EndpointUrlAsync("automatic", root));

        var missingErr = await Assert.ThrowsAsync<IcicleError>(() => EndpointFileHandle.EndpointUrlAsync("auto", root));
        Assert.Equal(IcicleErrorCodes.Disconnected, missingErr.Code);

        await using (var handle = EndpointFileHandle.Create(root))
        {
            await handle.WriteAsync("http://127.0.0.1:4107/__icicle/rpc", ["edit"]);
            Assert.Equal("http://127.0.0.1:4107/__icicle/rpc", await EndpointFileHandle.EndpointUrlAsync("auto", root));
            Assert.Equal("http://127.0.0.1:4107/__icicle/rpc/edit", await EndpointFileHandle.EndpointUrlAsync("auto/edit", root));
        }

        var file = Path.Combine(root, EndpointFile.EndpointFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        foreach (var content in new[] { "{not-json", "", "null", "{}", "{\"url\":123}", "{\"url\":\"\"}" })
        {
            await File.WriteAllTextAsync(file, content);
            var err = await Assert.ThrowsAsync<IcicleError>(() => EndpointFileHandle.EndpointUrlAsync("auto", root));
            Assert.Equal(IcicleErrorCodes.Disconnected, err.Code);
        }
    }

    [Fact]
    public async Task ProjectTemplateCopierListsFiltersRejectsBadOrNonEmptyTargetsAndSanitizesMonorepoExamples()
    {
        var baseDir = CreateTempDir("icicle-io-tpl-");
        var templates = Path.Combine(baseDir, "node_modules", "pkg", "templates");
        var examples = Path.Combine(baseDir, "examples");

        static async Task Seed(string root, params string[] relPaths)
        {
            foreach (var rel in relPaths)
            {
                var full = Path.Combine(root, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, rel);
            }
        }

        Assert.Empty(ProjectTemplateCopier.ListProjectTemplates(Path.Combine(baseDir, "missing")));

        await Seed(Path.Combine(templates, "3d"), "project.icicle", "src/Game.cs", ".icicle/cache", "dist/out.js", "release/app", "node_modules/dep/x.js", "bin/Debug/a.dll", "obj/Debug/a.cache");
        await Seed(Path.Combine(templates, "2d"), "project.icicle");
        await File.WriteAllTextAsync(Path.Combine(templates, "README.md"), "ignore");

        // Duplicate name in second root must lose to earlier root.
        await Seed(Path.Combine(examples, "3d"), "project.icicle", "from-examples.txt");
        // Non-project packages (package.json or *.csproj without project.icicle) are skipped.
        await Seed(Path.Combine(examples, "hello-js"), "package.json");
        await Seed(Path.Combine(examples, "hello-cs"), "Hello.csproj");
        // Monorepo TS example (package.json + project.icicle).
        await Seed(
            Path.Combine(examples, "particles"),
            "project.icicle",
            "src/game.ts",
            "assets/main.scene",
            "package.json",
            "vite.config.ts",
            "tsconfig.json",
            "tsconfig.workspace.json",
            "scripts/gen.ts",
            "__golden__/end.png",
            ".tsbuild/info",
            ".icicle/x",
            "dist/out.js");
        // Monorepo .NET example (*.csproj + project.icicle).
        await Seed(
            Path.Combine(examples, "physics"),
            "project.icicle",
            "Physics.csproj",
            "Src/Game.cs",
            "Assets/Animations/hero.animgraph",
            "bin/Release/p.dll",
            "obj/Release/p.cache",
            "scripts/tool.cs",
            "Golden/shot.png",
            "__golden__/legacy.png");

        string[] roots = [templates, examples];
        Assert.Equal(["2d", "3d", "particles", "physics"], ProjectTemplateCopier.ListProjectTemplates(roots));

        // Bad or escaping template names do not create targetDir.
        var badTarget = Path.Combine(baseDir, "never-created");
        foreach (var bad in new[] { "", ".", "..", "missing", "../templates/3d", "3d/../2d", Path.Combine(templates, "3d") })
        {
            var res = await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, bad, badTarget);
            Assert.False(res.IsOk);
            Assert.Equal(CopyProjectTemplateFailureReason.BadTemplate, res.FailureReason);
            Assert.Equal(["2d", "3d", "particles", "physics"], res.Available);
        }
        Assert.False(Directory.Exists(badTarget));

        // Non-empty target rejected without altering contents; empty target allowed.
        var occupied = Path.Combine(baseDir, "occupied");
        Directory.CreateDirectory(occupied);
        await File.WriteAllTextAsync(Path.Combine(occupied, "keep.txt"), "mine");
        var notEmpty = await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, "2d", occupied);
        Assert.False(notEmpty.IsOk);
        Assert.Equal(CopyProjectTemplateFailureReason.NotEmpty, notEmpty.FailureReason);
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(occupied, "keep.txt")));

        // Earlier root wins for "3d", and tooling dirs inside template are filtered even when template root sits under node_modules.
        var dest3d = Path.Combine(baseDir, "nested", "my-3d");
        var ok3d = await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, "3d", dest3d);
        Assert.True(ok3d.IsOk);
        Assert.Equal(Path.GetFullPath(dest3d), ok3d.Directory);
        Assert.Equal(["project.icicle", "src"], new DirectoryInfo(dest3d).GetFileSystemInfos().Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        // Existing empty directory succeeds.
        var emptyDir = Path.Combine(baseDir, "empty-dest");
        Directory.CreateDirectory(emptyDir);
        Assert.True((await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, "2d", emptyDir)).IsOk);

        // Monorepo example with legacy package.json is sanitized and receives standalone dotfiles without tsconfig.json.
        var destParticles = Path.Combine(baseDir, "out-particles");
        var okParticles = await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, "particles", destParticles);
        Assert.True(okParticles.IsOk);
        Assert.Equal(
            [".gitattributes", ".gitignore", ".vscode", "assets", "project.icicle", "src"],
            new DirectoryInfo(destParticles).GetFileSystemInfos().Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        var gitattributes = await File.ReadAllTextAsync(Path.Combine(destParticles, ".gitattributes"));
        Assert.Contains("project.icicle text eol=lf linguist-language=TOML\n", gitattributes, StringComparison.Ordinal);
        Assert.Contains("*.animgraph text eol=lf linguist-language=TOML\n", gitattributes, StringComparison.Ordinal);
        Assert.Contains("*.import text eol=lf linguist-language=TOML -merge\n", gitattributes, StringComparison.Ordinal);
        Assert.Contains("*.uid text eol=lf linguist-language=TOML -merge\n", gitattributes, StringComparison.Ordinal);

        var vsCodeSettings = await File.ReadAllTextAsync(Path.Combine(destParticles, ".vscode", "settings.json"));
        Assert.Contains("\"*.animgraph\": \"toml\"", vsCodeSettings, StringComparison.Ordinal);

        foreach (var extension in new[] { "tilemap", "tileset", "locale", "logic", "terrain", "plants" })
        {
            Assert.Contains($"*.{extension} text eol=lf linguist-language=TOML\n", gitattributes, StringComparison.Ordinal);
            Assert.Contains($"\"*.{extension}\": \"toml\"", vsCodeSettings, StringComparison.Ordinal);
        }

        var gitignore = await File.ReadAllTextAsync(Path.Combine(destParticles, ".gitignore"));
        Assert.Contains(".icicle/\n", gitignore, StringComparison.Ordinal);
        Assert.Contains("bin/\n", gitignore, StringComparison.Ordinal);
        Assert.Contains("obj/\n", gitignore, StringComparison.Ordinal);
        Assert.Contains("dist/\n", gitignore, StringComparison.Ordinal);
        Assert.Contains("release/\n", gitignore, StringComparison.Ordinal);
        Assert.DoesNotContain("node_modules/", gitignore, StringComparison.Ordinal);

        // Monorepo .NET example replaces its monorepo *.csproj with a clean standalone <dir>.csproj.
        var destPhysics = Path.Combine(baseDir, "out-physics");
        var okPhysics = await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, "physics", destPhysics);
        Assert.True(okPhysics.IsOk);
        Assert.Equal(
            [".gitattributes", ".gitignore", ".vscode", "AGENTS.md", "Assets", "Src", "out-physics.csproj", "project.icicle"],
            new DirectoryInfo(destPhysics).GetFileSystemInfos().Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.True(File.Exists(Path.Combine(destPhysics, "Assets", "Animations", "hero.animgraph")));
        var generatedCsproj = await File.ReadAllTextAsync(Path.Combine(destPhysics, "out-physics.csproj"));
        Assert.Contains("<TargetFramework>net11.0</TargetFramework>", generatedCsproj, StringComparison.Ordinal);
        Assert.Contains("<EnableDefaultCompileItems>false</EnableDefaultCompileItems>", generatedCsproj, StringComparison.Ordinal);
        Assert.Contains("<Compile Include=\"Src/**/*.cs\" />", generatedCsproj, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectTemplateCopierMapsPascalCaseDirectoriesToCanonicalSlugsAndAcceptsCaseInsensitiveAliases()
    {
        var baseDir = CreateTempDir("icicle-io-slugs-");
        var templates = Path.Combine(baseDir, "templates");
        var examples = Path.Combine(baseDir, "examples");

        static async Task Seed(string root, params string[] relPaths)
        {
            foreach (var rel in relPaths)
            {
                var full = Path.Combine(root, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, rel);
            }
        }

        await Seed(Path.Combine(templates, "Template2D"), "project.icicle", "src/Game.cs");
        await Seed(Path.Combine(templates, "Template3D"), "project.icicle", "src/Game.cs", "Golden/ref.png", "__golden__/old.png", "release/out");
        await Seed(Path.Combine(templates, "TemplateCustom"), "project.icicle");
        await Seed(Path.Combine(examples, "3d"), "project.icicle", "from-examples.txt");
        foreach (var ex in new[] { "Crowd", "Hello", "Orrery", "Particles", "PhysicsPile", "RealtimeGi", "Showcase", "Swarm", "UiUpscale", "VirtualGeometry" })
            await Seed(Path.Combine(examples, ex), "project.icicle", "src/Game.cs", "Golden/shot.png");

        string[] roots = [templates, examples];
        Assert.Equal(
            ["2d", "3d", "crowd", "hello", "orrery", "particles", "physics-pile", "realtime-gi", "showcase", "swarm", "template-custom", "ui-upscale", "virtual-geometry"],
            ProjectTemplateCopier.ListProjectTemplates(roots));

        foreach (var (alias, index) in new[] { "3d", "3D", "Template3D", "template3d" }.Select((a, i) => (a, i)))
        {
            var dest = Path.Combine(baseDir, $"out-3d-{index}");
            var res = await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, alias, dest);
            Assert.True(res.IsOk, $"Expected alias '{alias}' to succeed.");
            Assert.False(File.Exists(Path.Combine(dest, "from-examples.txt")));
            Assert.False(Directory.Exists(Path.Combine(dest, "Golden")));
            Assert.False(Directory.Exists(Path.Combine(dest, "__golden__")));
            Assert.False(Directory.Exists(Path.Combine(dest, "release")));
        }

        foreach (var (alias, index) in new[] { "physics-pile", "PHYSICS-PILE", "PhysicsPile", "physicspile" }.Select((a, i) => (a, i)))
        {
            var dest = Path.Combine(baseDir, $"out-pp-{index}");
            var res = await ProjectTemplateCopier.CopyProjectTemplateAsync(roots, alias, dest);
            Assert.True(res.IsOk, $"Expected alias '{alias}' to succeed.");
            Assert.True(File.Exists(Path.Combine(dest, "src", "Game.cs")));
            Assert.False(Directory.Exists(Path.Combine(dest, "Golden")));
        }
    }
}
