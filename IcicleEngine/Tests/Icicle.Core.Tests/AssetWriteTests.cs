using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

/// <summary>What an App does with the files it writes itself, through the <c>asset.*</c> methods and the store behind them.</summary>
public sealed class AssetWriteTests
{
    private const string Red = "id = \"m111111111\"\ncolor = \"red\"\n";

    internal static readonly AssetKindDefinition Material = AssetKindDefinition.DefineSync(
        "game.material",
        static (bytes, _) => Encoding.UTF8.GetString(bytes) is var text && text.Contains("\"none\"", StringComparison.Ordinal)
            ? throw new FormatException("needs a color")
            : text,
        extensions: [".mat"],
        look: new AssetLook("Paint", "brush", "material"),
        author: static (json, _) => Encoding.UTF8.GetBytes(TomlEmitter.Emit(json as JsonObject ?? [])));

    internal static readonly AssetKindDefinition Mesh = AssetKindDefinition.DefineSync("game.mesh", static (bytes, _) => Encoding.UTF8.GetString(bytes));

    // Imports to the text of the file, its Import Settings and the file it reads beside it.
    internal static readonly ImporterDefinition Model = new(
        id: "game.model",
        version: 1,
        extensions: [".model"],
        produces: ["game.mesh", "game.material"],
        settingsSchema: JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["scale"] = JsonSchemaValidator.NumberSchema(),
            ["size"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema()),
            ["remap"] = JsonSchemaValidator.OpenObjectSchema(),
        }),
        defaults: new JsonObject { ["scale"] = 1.0, ["size"] = new JsonArray(1.0, 1.0) },
        look: new AssetLook("Model", "cube", "mesh"),
        kindOf: static sub => sub == "mesh" ? "game.mesh" : "game.material",
        remap: static (sub, newRef) => new JsonObject { ["remap"] = new JsonObject { [sub] = newRef } },
        importAsync: static async ctx =>
        {
            var own = Encoding.UTF8.GetString(await ctx.ReadAsync(ctx.Path));
            var buffer = Encoding.UTF8.GetString(await ctx.ReadAsync("assets/hero.bin"));
            return new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["mesh"] = Encoding.UTF8.GetBytes($"{own}+{buffer}@{ctx.Settings.Number("scale")}"),
                ["body"] = Encoding.UTF8.GetBytes("{\"color\":\"amber\"}"),
            };
        });

    internal static async Task<(App App, ProtocolClient Client, MemoryAssetSource Files)> StartAsync(bool assignIds = false, params IRegistrable[] more)
    {
        var files = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/red.mat"] = Red,
            ["assets/hero.model"] = "hero",
            ["assets/hero.model.import"] = "id = \"h222222222\"\nscale = 2.0\n",
            ["assets/hero.bin"] = "one",
        });
        var app = App.Create(new AppOptions(
            Plugins:
            [
                InspectionPlugin.Instance,
                new PluginDefinition("icicle.terrain", register: [TerrainField.Kind]),
                new PluginDefinition("game.assets", register:
                [
                    Material,
                    Mesh,
                    Model,
                    files,
                    .. more,
                ]),
            ],
            Host: new EditHost(assignIds)));
        await app.StartAsync();
        return (app, new ProtocolClient(app.Inspection.CreateHandler()), files);
    }

    internal sealed class EditHost(bool assignIds, IHostFiles? files = null) : IHost
    {
        public IHostFiles? Files => files;
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
        public bool AssignIds => assignIds;
    }

    internal static string Text(MemoryAssetSource files, string path)
    {
        Assert.True(files.TryGetText(path, out var text), $"There is no \"{path}\".");
        return text;
    }

    internal static async Task<JsonObject> CallAsync(ProtocolClient client, string method, JsonObject args) =>
        (await client.CallAsync(method, args))!.AsObject();

    private static async Task AssertConflictAsync(ProtocolClient client, string method, JsonObject args)
    {
        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync(method, args));
        Assert.Equal(IcicleErrorCodes.Conflict, err.Code);
    }

    internal static async Task<uint> LoadedAsync(App app, string reference)
    {
        var handle = app.Assets.Load(reference);
        await app.Assets.SettledAsync();
        app.Step(0);
        Assert.Equal(AssetState.Ready, app.Assets.GetState(handle));
        return handle;
    }

    [Fact]
    public async Task CreatingAFileThatExistsIsAConflictAndLeavesIt()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;

        await AssertConflictAsync(client, "asset.write", new() { ["path"] = "assets/red.mat", ["text"] = "color = \"blue\"\n", ["create"] = true });

        Assert.Equal(Red, Text(files, "assets/red.mat"));
    }

    [Fact]
    public async Task OfManyCreatesOfOneFileOnlyOneSucceeds()
    {
        var (app, _, files) = await StartAsync();
        await using var __ = app;
        using var start = new Barrier(8);

        var won = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Factory.StartNew(async () =>
        {
            start.SignalAndWait();
            try
            {
                await app.Assets.WriteFileAsync("assets/new.txt", Encoding.UTF8.GetBytes($"{i}"), create: true);
                return i;
            }
            catch (IcicleError ex) when (ex.Code == IcicleErrorCodes.Conflict)
            {
                return -1;
            }
        }, TaskCreationOptions.LongRunning).Unwrap()));

        Assert.Equal(Text(files, "assets/new.txt"), $"{Assert.Single(won, static i => i >= 0)}");
    }

    [Theory]
    [InlineData("assets/taken.model")]
    [InlineData("assets/taken.model.import")]
    public async Task CopyingOntoATakenNameIsAConflictAndCopiesNothing(string taken)
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        files.SetText(taken, "kept");

        await AssertConflictAsync(client, "asset.copy", new() { ["from"] = "assets/hero.model", ["to"] = "assets/taken.model" });

        Assert.Equal("kept", Text(files, taken));
        Assert.Single(await files.ListAsync(), static p => p.StartsWith("assets/taken", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExtractingOntoATakenNameIsAConflictAndRemapsNothing()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;

        await AssertConflictAsync(client, "asset.extract", new() { ["ref"] = "game.material:h222222222#body", ["path"] = "assets/red.mat" });

        Assert.Equal(Red, Text(files, "assets/red.mat"));
        Assert.DoesNotContain("remap", Text(files, "assets/hero.model.import"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWriteReloadsTheAssetAndReportsTheGenerationItWillHave()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        var handle = await LoadedAsync(app, "game.material:m111111111");
        await app.Assets.PreviewJsonAsync("game.material:m111111111", new JsonObject { ["color"] = "yellow" });

        var written = await CallAsync(client, "asset.write", new() { ["path"] = "assets/red.mat", ["json"] = new JsonObject { ["color"] = "blue" } });

        var reloaded = Assert.Single(written["reloaded"]!.AsArray())!;
        Assert.Equal("game.material:m111111111", reloaded["ref"]!.GetValue<string>());
        await app.Assets.SettledAsync();
        app.Step(0);
        var info = app.Assets.GetInfo(handle)!;
        Assert.Equal(info.Generation, reloaded["generation"]!.GetValue<int>());
        Assert.False(info.Previewed);
        Assert.Contains("blue", app.Assets.GetData<string>(handle), StringComparison.Ordinal);
        Assert.Contains("assets/red.mat", app.Assets.FileChanges.ReadSince(0).Records);
    }

    [Fact]
    public async Task AWriteReportsNoReloadWhereNothingRequestedTheFile()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;

        var written = await CallAsync(client, "asset.write", new() { ["path"] = "assets/red.mat", ["text"] = "color = \"blue\"\n" });

        Assert.Empty(written["reloaded"]!.AsArray());
    }

    [Theory]
    [InlineData("assets/hero.model", "villain", "villain+one@2")]
    [InlineData("assets/hero.bin", "two", "hero+two@2")]
    [InlineData("assets/hero.model.import", "scale = 3.0\n", "hero+one@3")]
    public async Task AnImportedAssetReloadsWithEveryFileItsImportReads(string path, string text, string mesh)
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        var handle = await LoadedAsync(app, "game.mesh:h222222222#mesh");
        Assert.Equal("hero+one@2", app.Assets.GetData<string>(handle));

        await CallAsync(client, "asset.write", new() { ["path"] = path, ["text"] = text });

        await app.Assets.SettledAsync();
        app.Step(0);
        Assert.Equal(mesh, app.Assets.GetData<string>(handle));
    }

    [Fact]
    public async Task ConfiguringAndDeletingAFileReportTheReloadsTheyQueued()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        var mesh = await LoadedAsync(app, "game.mesh:h222222222#mesh");
        var red = await LoadedAsync(app, "game.material:m111111111");

        var configured = await CallAsync(client, "asset.configure", new() { ["path"] = "assets/hero.model", ["patch"] = new JsonObject { ["scale"] = 4.0 } });
        var deleted = await CallAsync(client, "asset.delete", new() { ["path"] = "assets/red.mat" });

        Assert.Equal("game.mesh:h222222222#mesh", Assert.Single(configured["reloaded"]!.AsArray())!["ref"]!.GetValue<string>());
        Assert.Equal("game.material:m111111111", Assert.Single(deleted["reloaded"]!.AsArray())!["ref"]!.GetValue<string>());
        await app.Assets.SettledAsync();
        app.Step(0);
        Assert.Equal("hero+one@4", app.Assets.GetData<string>(mesh));
        Assert.Equal(AssetState.Failed, app.Assets.GetState(red));
    }

    [Fact]
    public async Task AMovedFileKeepsItsHandlesAndTheyLoadFromTheNewPath()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        var mesh = await LoadedAsync(app, "game.mesh:h222222222#mesh");

        await client.CallAsync("asset.move", new JsonObject { ["from"] = "assets/hero.model", ["to"] = "assets/villain.model" });
        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/villain.model", ["text"] = "villain" });

        await app.Assets.SettledAsync();
        app.Step(0);
        Assert.Equal("villain+one@2", app.Assets.GetData<string>(mesh));
        Assert.Equal("h222222222", app.Assets.Index.IdOf("assets/villain.model"));
    }

    [Fact]
    public async Task AWrittenFileKeepsItsAssetIdWhateverTheBytesSay()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;

        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/red.mat", ["text"] = "color = \"blue\"\n" });
        Assert.Equal("id = \"m111111111\"\ncolor = \"blue\"\n", Text(files, "assets/red.mat"));

        await client.CallAsync("asset.write", new JsonObject
        {
            ["path"] = "assets/red.mat",
            ["base64"] = Convert.ToBase64String("id = \"z999999999\"\ncolor = \"green\"\n"u8),
        });
        Assert.Equal("id = \"m111111111\"\ncolor = \"green\"\n", Text(files, "assets/red.mat"));

        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/hero.model.import", ["text"] = "scale = 3.0\n" });
        Assert.Equal("h222222222", app.Assets.Index.IdOf("assets/hero.model"));
    }

    [Fact]
    public async Task ACreatedFileGetsAnAssetIdOfItsOwn()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;

        // The id of another file is not taken over; one no file has is kept.
        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/blue.mat", ["text"] = Red, ["create"] = true });
        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/given.mat", ["text"] = "id = \"g333333333\"\n", ["create"] = true });
        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/new.model", ["text"] = "new", ["create"] = true });

        var blue = app.Assets.Index.IdOf("assets/blue.mat");
        Assert.True(AssetId.IsValid(blue));
        Assert.NotEqual("m111111111", blue);
        Assert.Equal($"id = \"{blue}\"\ncolor = \"red\"\n", Text(files, "assets/blue.mat"));
        Assert.Equal("m111111111", app.Assets.Index.IdOf("assets/red.mat"));
        Assert.Equal("g333333333", app.Assets.Index.IdOf("assets/given.mat"));
        Assert.True(AssetId.IsValid(app.Assets.Index.IdOf("assets/new.model")));
        Assert.Equal("new", Text(files, "assets/new.model"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnEditingSessionGivesAnIdToANewFileThatWasNotAskedToBeCreated(bool assignIds)
    {
        var (app, client, _) = await StartAsync(assignIds);
        await using var __ = app;

        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/new.mat", ["text"] = "color = \"blue\"\n" });

        Assert.Equal(assignIds, app.Assets.Index.IdOf("assets/new.mat") is not null);
    }

    [Theory]
    [InlineData("assets/red.mat", "m111111111")]
    [InlineData("assets/hero.model", "h222222222")]
    public async Task AFileWrittenWhereOneWasLostHasItsAssetId(string path, string id)
    {
        var (app, client, _) = await StartAsync(assignIds: true);
        await using var __ = app;
        await client.CallAsync("asset.delete", new JsonObject { ["path"] = path });

        await client.CallAsync("asset.write", new JsonObject { ["path"] = path, ["text"] = "" });

        Assert.Equal(id, app.Assets.Index.IdOf(path));
    }

    [Fact]
    public async Task ATextWhoseIdIsNoAssetIdIsRefused()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;

        await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/red.mat", ["text"] = "id = \"nope\"\n" }));

        Assert.Equal(Red, Text(files, "assets/red.mat"));
    }

    [Fact]
    public async Task ACopyHasAnAssetIdOfItsOwnAndTheImportSettingsOfTheOriginal()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;

        await client.CallAsync("asset.copy", new JsonObject { ["from"] = "assets/red.mat", ["to"] = "assets/copy.mat" });
        await client.CallAsync("asset.copy", new JsonObject { ["from"] = "assets/hero.model", ["to"] = "assets/copy.model" });

        Assert.Empty(app.Assets.Index.Duplicates());
        Assert.Equal("m111111111", app.Assets.Index.IdOf("assets/red.mat"));
        Assert.Equal("h222222222", app.Assets.Index.IdOf("assets/hero.model"));
        Assert.Equal($"id = \"{app.Assets.Index.IdOf("assets/copy.mat")}\"\ncolor = \"red\"\n", Text(files, "assets/copy.mat"));
        Assert.Equal($"id = \"{app.Assets.Index.IdOf("assets/copy.model")}\"\nscale = 2.0\n", Text(files, "assets/copy.model.import"));
    }

    [Fact]
    public async Task JsonIsWrittenAsTomlOnlyToAFileThatIsToml()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        var json = new JsonObject { ["scale"] = 2, ["look"] = "game.material:assets/red.mat" };

        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/data.json", ["json"] = json.DeepClone() });
        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/blue.mat", ["json"] = json.DeepClone() });

        Assert.True(JsonNode.DeepEquals(json, JsonNode.Parse(Text(files, "assets/data.json"))));
        // A reference by path is written by id, only where strings are references.
        Assert.Equal("game.material:m111111111", TomlParser.Parse(Text(files, "assets/blue.mat"))["look"]!.GetValue<string>());
    }

    [Fact]
    public async Task AWriteTakesExactlyOneOfItsPayloads()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;

        foreach (var args in new JsonObject[]
        {
            new() { ["path"] = "assets/red.mat" },
            new() { ["path"] = "assets/red.mat", ["text"] = "", ["json"] = new JsonObject() },
        })
        {
            var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("asset.write", args));
            Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);
        }
        Assert.Equal(Red, Text(files, "assets/red.mat"));
    }

    /// <summary>Files whose scan for Asset Ids can be held once, after it has read them.</summary>
    private sealed class SlowScan(MemoryAssetSource files) : IAssetSource
    {
        private int _hold;
        private readonly TaskCompletionSource _scanned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _resume = new();

        public string Id => files.Id;
        public string Prefix => files.Prefix;
        public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) => files.ReadAsync(relativePath, cancellationToken);

        public Task HoldNext()
        {
            _hold = 1;
            return _scanned.Task;
        }

        public void Resume() => _resume.Set();

        public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings)
        {
            var ids = files.GetIds(authoredEndings).ToArray();
            if (Interlocked.Exchange(ref _hold, 0) == 1)
            {
                _scanned.SetResult();
                _resume.Wait();
            }
            return ids;
        }
    }

    [Fact]
    public async Task AnOlderScanDoesNotTakeAwayTheIdANewerOneFound()
    {
        var files = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string> { ["assets/red.mat"] = Red });
        var source = new SlowScan(files);
        await using var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game.assets", register: [Material, source])]));
        await app.StartAsync();

        var scanned = source.HoldNext();
        var older = Task.Run(app.Assets.RefreshIds);
        await scanned;
        await files.WriteAsync("assets/blue.mat", Encoding.UTF8.GetBytes("id = \"b333333333\"\ncolor = \"blue\"\n"));
        var newer = Task.Run(app.Assets.RefreshIds);
        await Task.WhenAny(newer, Task.Delay(200)); // It either overtakes the older one here or waits for it.
        source.Resume();
        await Task.WhenAll(older, newer);

        Assert.Equal("assets/blue.mat", app.Assets.Index.PathOf("b333333333"));
    }

    [Fact]
    public async Task AFileMovedToAPathWhoseRequestFailedAnswersThatRequest()
    {
        var (app, _, files) = await StartAsync();
        await using var running = app;
        await files.WriteAsync("assets/plain.txt", Encoding.UTF8.GetBytes("plain"));
        var missing = app.Assets.Load("game.mesh:assets/later.txt");
        var plain = app.Assets.Load("game.mesh:assets/plain.txt");
        await app.Assets.SettledAsync();
        app.Assets.ApplyPending();
        Assert.Equal(AssetState.Failed, app.Assets.GetState(new AssetHandle(missing)));

        await AssetAuthoring.MoveAsync(app.Assets, "assets/plain.txt", "assets/later.txt");

        Assert.Equal("plain", app.Assets.GetData<string>(plain));
        Assert.Equal("plain", app.Assets.GetData<string>(missing));
    }

    [Fact]
    public async Task AFileMovedToAPathOfAnAssetThatIsStillLoadedKeepsAnsweringItsOwnRequest()
    {
        var (app, client, files) = await StartAsync();
        await using var running = app;
        await files.WriteAsync("assets/plain.txt", Encoding.UTF8.GetBytes("plain"));
        await files.WriteAsync("assets/later.txt", Encoding.UTF8.GetBytes("before"));
        var later = app.Assets.Load("game.mesh:assets/later.txt");
        var plain = app.Assets.Load("game.mesh:assets/plain.txt");
        await app.Assets.SettledAsync();
        app.Assets.ApplyPending();
        await files.RemoveAsync("assets/later.txt");

        await AssetAuthoring.MoveAsync(app.Assets, "assets/plain.txt", "assets/later.txt");
        await CallAsync(client, "asset.write", new() { ["path"] = "assets/later.txt", ["text"] = "edited" });
        await app.Assets.SettledAsync();
        app.Assets.ApplyPending();

        Assert.Equal(["Ready edited", "Ready edited"], new[] { plain, later }.Select(h => $"{app.Assets.GetState(new AssetHandle(h))} {app.Assets.GetData<string>(h)}"));
    }

    [Fact]
    public async Task ConfiguringMergesIntoTheSettingsInEffectAndWritesOnlyWhatIsNotADefault()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        Task<JsonObject> ConfigureAsync(string patch) =>
            CallAsync(client, "asset.configure", new() { ["path"] = "assets/hero.model", ["patch"] = JsonNode.Parse(patch) });

        var configured = await ConfigureAsync("""{"size":{"1":3.5},"remap":{"body":"game.material:assets/red.mat"}}""");
        Assert.Equal("""{"scale":2,"size":[1,3.5],"remap":{"body":"game.material:m111111111"}}""", configured["settings"]!.ToJsonString());
        Assert.Equal("h222222222", app.Assets.Index.IdOf("assets/hero.model"));

        // Null puts a setting back to its default.
        configured = await ConfigureAsync("""{"scale":null,"size":null,"remap":null}""");
        Assert.Equal("""{"scale":1,"size":[1,1]}""", configured["settings"]!.ToJsonString());
        Assert.Equal("id = \"h222222222\"\n", Text(files, "assets/hero.model.import"));
    }

    [Theory]
    [InlineData("assets/red.mat", """{"scale":2}""", "path")]
    [InlineData("assets/hero.model", """{"scale":"big"}""", "patch.scale")]
    [InlineData("assets/hero.model", """{"speed":2}""", "patch.speed")]
    [InlineData("assets/hero.model", """{"size":{"2":1}}""", "patch.size[2]")]
    public async Task SettingsTheImporterDoesNotTakeAreRefusedAndNotWritten(string path, string patch, string at)
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        var before = Text(files, "assets/hero.model.import");

        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("asset.configure", new JsonObject { ["path"] = path, ["patch"] = JsonNode.Parse(patch) }));

        Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);
        Assert.Contains($"\"{at}\"", err.Message, StringComparison.Ordinal);
        Assert.Equal(before, Text(files, "assets/hero.model.import"));
        Assert.False(files.ContainsFile("assets/red.mat.import"));
    }

    [Fact]
    public async Task OfTwoConfiguresAtOnceNeitherLosesTheOthersChange()
    {
        var slow = new SlowSource();
        var (app, client, _) = await StartAsync(more: slow);
        await using var __ = app;

        var first = client.CallAsync("asset.configure", new JsonObject { ["path"] = "slow/hero.model", ["patch"] = new JsonObject { ["scale"] = 5.0 } });
        var second = client.CallAsync("asset.configure", new JsonObject { ["path"] = "slow/hero.model", ["patch"] = new JsonObject { ["size"] = new JsonArray(7.0) } });
        slow.Go.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal("""{"scale":5,"size":[7]}""", TomlParser.Parse(AssetId.WithoutAssetId(slow.Text)).ToJsonString());
    }

    // Holds back its reads until told to go, so that calls overlap.
    private sealed class SlowSource : IAssetSource
    {
        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Text { get; private set; } = "";
        public string Id => "game.slow";
        public string Prefix => "slow/";
        public bool CanWrite => true;

        public async Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            var text = Text;
            await Go.Task;
            return Encoding.UTF8.GetBytes(text);
        }

        public Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            Text = Encoding.UTF8.GetString(bytes.Span);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ASceneIsSavedOnlyToASceneFile()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;

        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("scene.save", new JsonObject { ["path"] = "assets/red.mat" }));

        Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);
        Assert.Equal(Red, Text(files, "assets/red.mat"));
        await client.CallAsync("scene.save", new JsonObject { ["path"] = "assets/main.scene" });
        Assert.True(files.ContainsFile("assets/main.scene"));
    }

    [Fact]
    public async Task AFileChangedOutsideReloadsAndIsRecordedButAnEchoOfTheAppsOwnWriteIsNot()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        var handle = await LoadedAsync(app, "game.material:m111111111");
        IReadOnlyList<string> Recorded() => app.Assets.FileChanges.ReadSince(0).Records;

        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/red.mat", ["text"] = "color = \"blue\"\n" });
        await AssertConflictAsync(client, "asset.write", new() { ["path"] = "assets/red.mat", ["text"] = "", ["create"] = true });
        await client.CallAsync("asset.move", new JsonObject { ["from"] = "assets/hero.bin", ["to"] = "assets/hero2.bin" });
        await client.CallAsync("asset.delete", new JsonObject { ["path"] = "assets/hero2.bin" });
        await app.Assets.SettledAsync();
        app.Step(0);
        var own = Recorded();
        var generation = app.Assets.GetInfo(handle)!.Generation;
        files.NotifyChanged("assets/red.mat", "assets/hero.bin", "assets/hero2.bin");
        await app.Assets.SettledAsync();
        Assert.Equal(own, Recorded());
        Assert.Equal(generation, app.Assets.GetInfo(handle)!.Generation);

        // An edit from outside is told of even right after an own write whose echo was not heard yet.
        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/red.mat", ["text"] = "color = \"green\"\n" });
        files.SetText("assets/red.mat", "id = \"m111111111\"\ncolor = \"black\"\n");
        files.NotifyChanged("assets/red.mat");
        await app.Assets.SettledAsync();
        app.Step(0);
        Assert.Contains("black", app.Assets.GetData<string>(handle), StringComparison.Ordinal);
        Assert.Equal([.. own, "assets/red.mat", "assets/red.mat"], Recorded());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditingSessionGivesAFileFromOutsideAnId(bool assignIds)
    {
        var (app, _, files) = await StartAsync(assignIds);
        await using var __ = app;

        files.SetText("assets/new.mat", "color = \"pink\"\n");
        files.SetText("assets/copy.mat", Red);
        files.SetText("assets/new.model", "new");
        files.NotifyChanged("assets/new.mat", "assets/copy.mat", "assets/new.model");
        await app.Assets.SettledAsync();

        var ids = app.Assets.Index;
        Assert.Equal("m111111111", ids.IdOf("assets/red.mat"));
        Assert.Equal(assignIds, ids.IdOf("assets/new.mat") is not null);
        Assert.Equal(assignIds, ids.IdOf("assets/copy.mat") is not null);
        Assert.Equal(assignIds, ids.IdOf("assets/new.model") is not null);
        Assert.Equal(assignIds, app.Assets.FileChanges.ReadSince(0).Records.Contains("assets/new.model.import"));
    }

    [Fact]
    public async Task AnEditingSessionStartsByGivingEveryFileAnId()
    {
        var unnamed = MemoryAssetSource.FromText("game.unnamed", new Dictionary<string, string> { ["old.mat"] = "color = \"red\"\n" }, prefix: "old/");
        var (app, _, _) = await StartAsync(assignIds: true, more: unnamed);
        await using var __ = app;

        Assert.True(AssetId.IsValid(app.Assets.Index.IdOf("old/old.mat")));
    }
}
