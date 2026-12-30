using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using static Icicle.Core.Tests.AssetWriteTests;

namespace Icicle.Core.Tests;

/// <summary>What moving, deleting, extracting and giving ids do to the references that documents hold, and which references are broken.</summary>
public sealed class AssetRefsTests
{
    // Every kind of holder: an authored Asset by id and by path, an array, Import Settings, the Project Manifest and Game code.
    private static Dictionary<string, string> Project() => new()
    {
        [ProjectManifestCodec.FileName] = "startScene = \"icicle.scene:assets/props/main.scene\" # the first one\n",
        ["assets/props/box.mat"] = "id = \"b111111111\"\ncolor = \"red\"\n",
        ["assets/props/raw.mat"] = "color = \"gray\"\n",
        ["assets/props/main.scene"] = "format = \"icicle.scene@1\"\nentities = []\n",
        ["assets/props/hero.model"] = "hero",
        ["assets/props/hero.model.import"] = "id = \"h222222222\"\n",
        ["assets/user.mat"] = """
            id = "v111111111"
            # Kept as it is.
            over = 'game.material:b111111111'
            under = "game.material:assets/props/raw.mat"
            all = ["game.material:h222222222#body", "game.material:assets/props/hero.model#body"]

            """,
        ["assets/hero.bin"] = "one",
        ["assets/other.model"] = "other",
        ["assets/other.model.import"] = "id = \"t333333333\"\n\n[remap]\nbody = \"game.material:assets/props/raw.mat\"\n",
        ["src/Game.cs"] = "// Starts here.\nvar box = \"assets/props/box.mat\";\nvar same = \"game.material:b111111111\";\n",
        ["src/Game.cs.uid"] = "id = \"g444444444\"\n",
    };

    /// <summary>Files that can be told to refuse a write, a move or a removal, the Project Manifest beside them included.</summary>
    private sealed class Disk(Dictionary<string, string> files) : IAssetSource, IHostFiles
    {
        private readonly MemoryAssetSource _all = MemoryAssetSource.FromText("game.disk", files);

        /// <summary>The paths at which the next write, move or removal fails, each once.</summary>
        public HashSet<string> Fails { get; } = [];

        /// <summary>What another program does as the App next writes at this path.</summary>
        public (string Path, Action Does)? Meanwhile { get; set; }

        public string Id => "game.disk";
        public string Prefix => "";
        public bool CanWrite => true;
        public bool CanMove => true;
        public bool CanRemove => true;

        public string? this[string path] => _all.TryGetText(path, out var text) ? text : null;
        public void Set(string path, string text) => _all.SetText(path, text);

        public async Task<Dictionary<string, string>> AllAsync() =>
            (await _all.ListAsync()).Where(static p => !p.StartsWith('.')).ToDictionary(static p => p, p => this[p]!);

        private Task At(string path, Func<Task> act)
        {
            if (Meanwhile is { } other && other.Path == path)
            {
                Meanwhile = null;
                other.Does();
            }
            if (!Fails.Remove(path)) return act();
            return Task.FromException(new IOException($"no room for \"{path}\""));
        }

        /// <summary>The file that cannot be read.</summary>
        public string? Locked { get; set; }

        public Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            path == Locked ? Task.FromException<byte[]>(new IOException("in use")) : _all.ReadAsync(path, cancellationToken);
        public Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
            At(path, () => ((IAssetSource)_all).WriteAsync(path, bytes, cancellationToken));
        public async Task<bool> CreateAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            var made = false;
            await At(path, async () => made = await ((IAssetSource)_all).CreateAsync(path, bytes, cancellationToken));
            return made;
        }
        public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) =>
            [.. (await _all.ListAsync(cancellationToken)).Where(static p => p.Contains('/') && !p.StartsWith('.'))];
        Task<IReadOnlyList<string>> IHostFiles.ListAsync(string directory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings) => ((IAssetSource)_all).GetIds(authoredEndings);
        public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) =>
            At(from, () => ((IAssetSource)_all).MoveAsync(from, to, cancellationToken));
        public Task RemoveAsync(string path, CancellationToken cancellationToken = default) =>
            At(path, () => ((IAssetSource)_all).RemoveAsync(path, cancellationToken));
    }

    // Makes a material of every name its file lists, one to a line.
    private static readonly ImporterDefinition Kit = new(
        id: "game.kit",
        version: 1,
        extensions: [".kit"],
        produces: ["game.material", "game.mesh"],
        settingsSchema: JsonSchemaValidator.EmptyObjectSchema(),
        defaults: [],
        kindOf: static _ => "game.material",
        importAsync: static async ctx => Encoding.UTF8.GetString(await ctx.ReadAsync(ctx.Path)).Split('\n')
            .ToDictionary(static name => name, static _ => "{\"color\":\"red\"}"u8.ToArray(), StringComparer.Ordinal));

    private static async Task<(App App, ProtocolClient Client, Disk Disk)> OpenAsync(Action<Dictionary<string, string>>? change = null, bool assignIds = false, string? fails = null)
    {
        var files = Project();
        change?.Invoke(files);
        var disk = new Disk(files);
        if (fails is not null) disk.Fails.Add(fails);
        var app = App.Create(new AppOptions(
            Plugins:
            [
                InspectionPlugin.Instance,
                new PluginDefinition("game.assets", register: [Material, Mesh, Model, Kit, disk]),
            ],
            Host: new EditHost(assignIds, disk)));
        await app.StartAsync();
        return (app, new ProtocolClient(app.Inspection!.CreateHandler()), disk);
    }

    private static async Task<IcicleError> RefusedAsync(ProtocolClient client, string method, JsonObject args, string code)
    {
        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync(method, args));
        Assert.True(code == err.Code, $"{err.Code}: {err.Message}");
        return err;
    }

    [Fact]
    public async Task MovingADirectoryTurnsReferencesByPathIntoReferencesById()
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;

        var gray = await LoadedAsync(app, "game.material:assets/props/raw.mat");
        var moved = await CallAsync(client, "asset.move", new() { ["from"] = "assets/props", ["to"] = "assets/set/old" });

        string IdOf(string path) => app.Assets.Index.IdOf(path)!;
        var raw = IdOf("assets/set/old/raw.mat");
        Assert.Equal($"startScene = \"icicle.scene:{IdOf("assets/set/old/main.scene")}\" # the first one\n", disk[ProjectManifestCodec.FileName]);
        Assert.Equal(
            $$"""
            id = "v111111111"
            # Kept as it is.
            over = 'game.material:b111111111'
            under = "game.material:{{raw}}"
            all = ["game.material:h222222222#body", "game.material:h222222222#body"]

            """, disk["assets/user.mat"]);
        Assert.Contains($"body = \"game.material:{raw}\"", disk["assets/other.model.import"], StringComparison.Ordinal);
        Assert.Equal(["assets/other.model.import", "assets/user.mat"], Names(moved["rewritten"]));
        Assert.True(moved["project"]!.GetValue<bool>());
        Assert.Equal(["box.mat", "hero.model", "hero.model.import", "main.scene", "raw.mat"],
            moved["moved"]!.AsArray().Select(static m => m!["from"]!.GetValue<string>()["assets/props/".Length..]).Order(StringComparer.Ordinal));
        Assert.Equal("""[{"file":"src/Game.cs","line":2}]""", moved["mentions"]!.ToJsonString());
        Assert.Empty((await CallAsync(client, "asset.broken_refs", []))["broken"]!.AsArray());
        await app.Assets.SettledAsync();
        app.Step(0);
        var known = app.Assets.GetInfo(gray)!;
        Assert.Equal(($"game.material:{raw}", "assets/set/old/raw.mat", AssetState.Ready), (known.Ref, known.Path, known.State));
        Assert.DoesNotContain((await disk.AllAsync()).Keys, static p => p.StartsWith("assets/props", StringComparison.Ordinal));
    }

    public static TheoryData<string> WhatAMoveWritesAndMoves => new(
        ProjectManifestCodec.FileName, "assets/user.mat", "assets/other.model.import", "assets/props/raw.mat",
        "assets/props/box.mat", "assets/props/hero.model.import", "assets/props/main.scene");

    [Theory]
    [MemberData(nameof(WhatAMoveWritesAndMoves))]
    public async Task AMoveThatFailsPartWayLeavesTheProjectAsItWas(string failing)
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        var gray = await LoadedAsync(app, "game.material:assets/props/raw.mat");
        var before = await disk.AllAsync();
        disk.Fails.Add(failing);

        var err = await RefusedAsync(client, "asset.move", new() { ["from"] = "assets/props", ["to"] = "assets/set" }, IcicleErrorCodes.BadState);

        Assert.Contains(failing, err.Message, StringComparison.Ordinal);
        Assert.Empty(disk.Fails);
        Assert.Equal(before, await disk.AllAsync());
        Assert.Equal("assets/props/box.mat", app.Assets.Index.PathOf("b111111111"));
        Assert.Equal(gray, await LoadedAsync(app, "game.material:assets/props/raw.mat"));
    }

    [Theory]
    [InlineData("asset.move", """{"from":"assets/props","to":"assets/set"}""", "assets/props/main.scene")]
    [InlineData("asset.extract", """{"ref":"game.material:h222222222#body","path":"assets/body.mat"}""", "assets/body.mat")]
    public async Task ADocumentSavedMeanwhileIsKeptAndTheRestPutBack(string method, string args, string writing)
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        var saved = await disk.AllAsync();
        saved["assets/user.mat"] += "# Saved by another.\n";
        disk.Meanwhile = (writing, () => disk.Set("assets/user.mat", saved["assets/user.mat"]));

        var err = await RefusedAsync(client, method, JsonNode.Parse(args)!.AsObject(), IcicleErrorCodes.Conflict);

        Assert.Contains("assets/user.mat", err.Message, StringComparison.Ordinal);
        Assert.Equal(saved, await disk.AllAsync());
    }

    [Fact]
    public async Task AssigningIdsLeavesADocumentSavedMeanwhileAndSaysSo()
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        var saved = disk["assets/user.mat"] + "# Saved by another.\n";
        disk.Meanwhile = ("assets/other.model.import", () => disk.Set("assets/user.mat", saved));

        var given = await CallAsync(client, "asset.assign_ids", []);

        Assert.Equal(saved, disk["assets/user.mat"]);
        Assert.Equal("assets/user.mat", Assert.Single(given["problems"]!.AsArray())!["path"]!.GetValue<string>());
        Assert.Contains("assets/other.model.import", given["rewritten"]!.AsArray().Select(static f => f!.GetValue<string>()));
    }

    [Fact]
    public async Task WhatAFailedMoveCouldNotPutBackIsKnownWhereItIs()
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        disk.Fails.UnionWith(["assets/props/hero.model", "assets/set/box.mat"]);

        var err = await RefusedAsync(client, "asset.move", new() { ["from"] = "assets/props", ["to"] = "assets/set" }, IcicleErrorCodes.BadState);

        Assert.Contains("assets/set/box.mat", err.Message, StringComparison.Ordinal);
        Assert.Equal("assets/set/box.mat", app.Assets.Index.PathOf("b111111111"));
        Assert.Contains("assets/set/box.mat", app.Assets.FileChanges.ReadSince(0).Records);
        Assert.NotNull(disk["assets/props/hero.model.import"]);
    }

    [Fact]
    public async Task AFileWrittenWithoutTheIdBesideItIsLoadedAllTheSame()
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        var mesh = app.Assets.Load("game.mesh:assets/new.model#mesh");
        await app.Assets.SettledAsync();
        app.Step(0);
        Assert.Equal(AssetState.Failed, app.Assets.GetState(mesh));
        disk.Fails.Add("assets/new.model.import");

        await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/new.model", ["text"] = "new", ["create"] = true }));

        await app.Assets.SettledAsync();
        app.Step(0);
        Assert.Equal("new+one@1", app.Assets.GetData<string>(mesh));
    }

    [Fact]
    public async Task AnEditingSessionStartsThoughTheIdsItSawCannotBeKept()
    {
        var (app, _, disk) = await OpenAsync(assignIds: true, fails: AssetIndex.SeenFile);
        await using var _1 = app;

        Assert.Empty(disk.Fails);
        Assert.Single(app.Log.Read().Records, static r => r.Level == LogLevel.Warn && r.Message.Contains(AssetIndex.SeenFile, StringComparison.Ordinal));
        Assert.NotNull(app.Assets.Index.IdOf("assets/props/raw.mat"));
    }

    [Fact]
    public async Task IdsSeenBeforeAreNotWrittenAgainAtTheStart()
    {
        var (first, _, disk) = await OpenAsync(assignIds: true);
        await first.DisposeAsync();
        var files = await disk.AllAsync();
        files[AssetIndex.SeenFile] = disk[AssetIndex.SeenFile]!;

        var (app, _, again) = await OpenAsync(all => { foreach (var (path, text) in files) all[path] = text; }, assignIds: true, fails: AssetIndex.SeenFile);
        await using var _1 = app;

        Assert.Equal([AssetIndex.SeenFile], again.Fails);
    }

    [Theory]
    [InlineData("assets/gone.mat", "assets/new.mat", IcicleErrorCodes.UnknownName)]
    [InlineData("assets/user.mat", "assets/other.model", IcicleErrorCodes.Conflict)]
    [InlineData("assets/user.mat", "assets/props", IcicleErrorCodes.Conflict)]
    [InlineData("assets/props", "src", IcicleErrorCodes.Conflict)]
    [InlineData("assets/user.mat", "assets/user.model", IcicleErrorCodes.InvalidParams)]
    [InlineData("assets/user.mat", "assets/.hidden/user.mat", IcicleErrorCodes.InvalidParams)]
    [InlineData("assets/user.mat", "assets/obj/user.mat", IcicleErrorCodes.InvalidParams)]
    [InlineData("assets/props", "assets/.old", IcicleErrorCodes.InvalidParams)]
    [InlineData("assets/props", "assets/bin", IcicleErrorCodes.InvalidParams)]
    [InlineData("assets/props", "assets/props/in", IcicleErrorCodes.InvalidParams)]
    public async Task AMoveThatCannotBeIsRefusedBeforeAnythingChanges(string from, string to, string code)
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        var before = await disk.AllAsync();

        await RefusedAsync(client, "asset.move", new() { ["from"] = from, ["to"] = to }, code);

        Assert.Equal(before, await disk.AllAsync());
    }

    [Fact]
    public async Task DeletingADirectoryTellsWhatItBreaksBeforeAndAfter()
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        await LoadedAsync(app, "game.material:b111111111");
        var before = await disk.AllAsync();

        var dry = await CallAsync(client, "asset.delete", new() { ["path"] = "assets/props", ["dryRun"] = true });

        Assert.Equal(before, await disk.AllAsync());
        Assert.Equal(["assets/props/box.mat", "assets/props/hero.model", "assets/props/hero.model.import", "assets/props/main.scene", "assets/props/raw.mat"], Names(dry["deleted"]));
        Assert.Equal(
            [
                "assets/other.model.import game.material:assets/props/raw.mat",
                "assets/user.mat game.material:assets/props/hero.model#body",
                "assets/user.mat game.material:assets/props/raw.mat",
                "assets/user.mat game.material:b111111111",
                "assets/user.mat game.material:h222222222#body",
                "project.icicle icicle.scene:assets/props/main.scene",
            ],
            dry["broken"]!.AsArray().Select(static b => $"{b!["file"]!.GetValue<string>()} {b["ref"]!.GetValue<string>()}").Order(StringComparer.Ordinal));
        Assert.Equal("""[{"file":"src/Game.cs","line":2},{"file":"src/Game.cs","line":3}]""", dry["mentions"]!.ToJsonString());
        Assert.Empty(dry["reloaded"]!.AsArray());

        var deleted = await CallAsync(client, "asset.delete", new() { ["path"] = "assets/props" });
        foreach (var key in new[] { "deleted", "broken", "mentions" }) Assert.Equal(dry[key]!.ToJsonString(), deleted[key]!.ToJsonString());
        Assert.Equal("game.material:b111111111", Assert.Single(deleted["reloaded"]!.AsArray())!["ref"]!.GetValue<string>());
        Assert.DoesNotContain((await disk.AllAsync()).Keys, static p => p.StartsWith("assets/props", StringComparison.Ordinal));
        await RefusedAsync(client, "asset.delete", new() { ["path"] = "assets/props", ["dryRun"] = true }, IcicleErrorCodes.UnknownName);
    }

    [Fact]
    public async Task DeletingAFileTakesTheOnesBesideItAndOnlyThoseReferences()
    {
        var (app, client, _) = await OpenAsync();
        await using var __ = app;

        var deleted = await CallAsync(client, "asset.delete", new() { ["path"] = "h222222222" });

        Assert.Equal(["assets/props/hero.model", "assets/props/hero.model.import"], Names(deleted["deleted"]));
        Assert.Equal(2, deleted["broken"]!.AsArray().Count);
        Assert.Empty(deleted["mentions"]!.AsArray());
    }

    [Fact]
    public async Task DeletingTheFileThatHoldsAnIdBreaksTheReferencesByThatIdOnly()
    {
        var (app, client, _) = await OpenAsync();
        await using var __ = app;

        var deleted = await CallAsync(client, "asset.delete", new() { ["path"] = "assets/props/hero.model.import", ["dryRun"] = true });

        Assert.Equal(["assets/props/hero.model.import"], Names(deleted["deleted"]));
        Assert.Equal("""[{"file":"assets/user.mat","ref":"game.material:h222222222#body"}]""", deleted["broken"]!.ToJsonString());
    }

    [Fact]
    public async Task ACodeFileThatCannotBeReadIsListedAndKeepsNothingFromMoving()
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        disk.Locked = "src/Game.cs";

        var broken = (await CallAsync(client, "asset.broken_refs", []))["broken"]!.AsArray();
        var moved = await CallAsync(client, "asset.move", new() { ["from"] = "assets/props/box.mat", ["to"] = "assets/box.mat" });

        var unreadable = Assert.Single(broken, static b => b!["reason"]!.GetValue<string>() == "unreadable")!;
        Assert.Equal("src/Game.cs", unreadable["file"]!.GetValue<string>());
        Assert.Contains("in use", unreadable["problem"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains(broken, static b => b!["reason"]!.GetValue<string>() == "path_ref");
        Assert.NotNull(disk["assets/box.mat"]);
        Assert.Equal("src/Game.cs", Assert.Single(moved["unreadable"]!.AsArray())!["file"]!.GetValue<string>());
        Assert.Equal("src/Game.cs", Assert.Single((await CallAsync(client, "asset.delete", new() { ["path"] = "assets/box.mat" }))["unreadable"]!.AsArray())!["file"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExtractingAnAssetPointsReferencesAndItsImportAtTheFile()
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;

        var made = await CallAsync(client, "asset.extract", new() { ["ref"] = "game.material:h222222222#body", ["path"] = "assets/body.mat" });

        var id = made["id"]!.GetValue<string>();
        Assert.Equal($"game.material:{id}", made["ref"]!.GetValue<string>());
        Assert.Equal($"id = \"{id}\"\ncolor = \"amber\"\n", disk["assets/body.mat"]);
        Assert.Contains($"all = [\"game.material:{id}\", \"game.material:{id}\"]", disk["assets/user.mat"], StringComparison.Ordinal);
        Assert.Equal(["assets/user.mat"], Names(made["rewritten"]));
        Assert.Equal($"id = \"h222222222\"\n[remap]\nbody = \"game.material:{id}\"\n", disk["assets/props/hero.model.import"]);
        Assert.Equal($"game.material:{id}", made["settings"]!["remap"]!["body"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("game.material:h222222222#body", "assets/body.model", IcicleErrorCodes.InvalidParams)]
    [InlineData("game.material:h222222222#boddy", "assets/body.mat", IcicleErrorCodes.UnknownName)]
    [InlineData("game.mesh:h222222222#mesh", "assets/body.mat", IcicleErrorCodes.InvalidParams)]
    [InlineData("game.material:b111111111", "assets/body.mat", IcicleErrorCodes.InvalidParams)]
    public async Task WhatCannotBeExtractedIsRefused(string reference, string path, string code)
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        var before = await disk.AllAsync();

        await RefusedAsync(client, "asset.extract", new() { ["ref"] = reference, ["path"] = path }, code);

        Assert.Equal(before, await disk.AllAsync());
    }

    [Theory]
    [InlineData("assets/body.mat")]
    [InlineData("assets/user.mat")]
    [InlineData("assets/props/hero.model.import")]
    public async Task AnExtractThatFailsPartWayLeavesTheProjectAsItWas(string failing)
    {
        var (app, client, disk) = await OpenAsync();
        await using var _ = app;
        var before = await disk.AllAsync();
        disk.Fails.Add(failing);

        await RefusedAsync(client, "asset.extract", new() { ["ref"] = "game.material:h222222222#body", ["path"] = "assets/body.mat" }, IcicleErrorCodes.BadState);

        Assert.Equal(before, await disk.AllAsync());
    }

    [Fact]
    public async Task AssigningIdsTurnsReferencesByPathIntoReferencesById()
    {
        var (app, client, disk) = await OpenAsync(static files => files["assets/torn.mat"] = "color = ");
        await using var _ = app;

        var given = await CallAsync(client, "asset.assign_ids", []);

        Assert.Equal(["assets/other.model.import", "assets/user.mat", ProjectManifestCodec.FileName], Names(given["rewritten"]));
        Assert.Contains($"icicle.scene:{app.Assets.Index.IdOf("assets/props/main.scene")}", disk[ProjectManifestCodec.FileName], StringComparison.Ordinal);
        Assert.Equal("assets/torn.mat", Assert.Single(given["problems"]!.AsArray())!["path"]!.GetValue<string>());
        Assert.Empty(Names((await CallAsync(client, "asset.assign_ids", []))["rewritten"]));
    }

    [Fact]
    public async Task BrokenReferencesAreFoundWhereverTheyAreWithWhatIsWrong()
    {
        var (app, client, _) = await OpenAsync(static files =>
        {
            files.Clear();
            files[ProjectManifestCodec.FileName] = "startScene = \"icicle.scene:s999999999\"\n";
            files["assets/box.mat"] = "id = \"b111111111\"\ncolor = \"red\"\n";
            files["assets/copy.mat"] = "id = \"c555555555\"\n";
            files["assets/twin.mat"] = "id = \"c555555555\"\n";
            files["assets/torn.mat"] = "color = ";
            files["assets/hero.model"] = "hero";
            files["assets/hero.model.import"] = "id = \"h222222222\"\n";
            files["assets/hero.bin"] = "one";
            files["assets/user.mat"] = """
                id = "v111111111"
                good = ["game.material:b111111111", "game.material:h222222222#body", "game.mesh:h222222222#mesh", "icicle.image:0"]
                bad = [
                    "game.paint:b111111111", "game.material:assets/gone.mat", "game.material:h222222222#boddy",
                    "game.material:h222222222#mesh", "game.mesh:b111111111", "game.material:assets/box.mat", "game.mesh:h222222222",
                ]
                """;
            files["src/Game.cs"] = "Load(\"game.mesh:h222222222#mesh\");\nLoad(\"game.mesh:h222222222#mush\");\nLoad($\"game.mesh:h222222222#{name}\");\n";
            files["src/Game.cs.uid"] = "id = \"g444444444\"\n";
        });
        await using var __ = app;

        var broken = (await CallAsync(client, "asset.broken_refs", []))["broken"]!.AsArray();

        Assert.Contains("TOML", broken.Single(static b => b!["reason"]!.GetValue<string>() == "unreadable")!["problem"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        foreach (var b in broken) b!.AsObject().Remove("problem");
        Assert.Equal(
            """
            {"file":"assets/copy.mat","ref":"c555555555","reason":"duplicate_id","candidates":["assets/copy.mat","assets/twin.mat"]}
            {"file":"assets/torn.mat","reason":"unreadable"}
            {"file":"assets/twin.mat","ref":"c555555555","reason":"duplicate_id","candidates":["assets/copy.mat","assets/twin.mat"]}
            {"file":"assets/user.mat","ref":"game.material:assets/box.mat","reason":"path_ref","path":"assets/box.mat","fix":"game.material:b111111111"}
            {"file":"assets/user.mat","ref":"game.material:assets/gone.mat","reason":"missing_file","path":"assets/gone.mat"}
            {"file":"assets/user.mat","ref":"game.material:h222222222#boddy","reason":"missing_asset","path":"assets/hero.model","candidates":["#body","#mesh"]}
            {"file":"assets/user.mat","ref":"game.material:h222222222#mesh","reason":"wrong_kind","path":"assets/hero.model"}
            {"file":"assets/user.mat","ref":"game.mesh:b111111111","reason":"wrong_kind","path":"assets/box.mat"}
            {"file":"assets/user.mat","ref":"game.mesh:h222222222","reason":"missing_asset","path":"assets/hero.model","candidates":["#body","#mesh"]}
            {"file":"assets/user.mat","ref":"game.paint:b111111111","reason":"unknown_kind"}
            {"file":"project.icicle","ref":"icicle.scene:s999999999","reason":"unknown_id"}
            {"file":"src/Game.cs","line":2,"ref":"game.mesh:h222222222#mush","reason":"missing_asset","path":"assets/hero.model","candidates":["#body","#mesh"]}
            """.ReplaceLineEndings("\n"),
            string.Join('\n', broken.Select(static b => b!.ToJsonString()).Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task AReferenceInCodeIsAWholeStringAndNoneThatIsPutTogether()
    {
        const string Unknown = "unknown_id game.material:k777777777";
        (string Code, string? Problem)[] lines =
        [
            ("""Load("game.material:k666666666#tin/Bob's Red");""", null),
            ("""Load("game.material:k666666666#tin/Bob's Blue");""", "missing_asset game.material:k666666666#tin/Bob's Blue"),
            ("""Load("game.material:k666666666#tin/24\" Wide");""", null),
            ("""Load(@"game.material:k666666666#tin/24"" Wide");""", null),
            ("""Load("game.material:k666666666#tin/" + name);""", null),
            ("""Load("game.material:k666666666#tin/Bob's" """, null),
            ("""    + rest);""", null),
            (""""Load("""game.material:k666666666#tin/Bob's""" + rest);"""", null),
            ("""Load($"game.material:k666666666#tin/{name}");""", null),
            ("""const string Tins = "game.material:k666666666#tin/", Kit = "game.material:k666666666";""", null),
            ("""Apply("{\"paint\":\"game.material:k666666666#tin/Bob's Green\"}");""", "missing_asset game.material:k666666666#tin/Bob's Green"),
            ("""Load("game.material:k777777777");""", Unknown),
            (""""Load("""game.material:k777777777""");"""", Unknown),
            // In escaped quotes, at the start, in the middle and at the end of a string, and all of it.
            ("""Apply("\"game.material:k777777777\" = paint");""", Unknown),
            ("""Apply("paint = \"game.material:k777777777\" now");""", Unknown),
            ("""Apply("paint = \"game.material:k777777777\"");""", Unknown),
            ("""Apply("\"game.material:k777777777\"");""", Unknown),
            (""""Apply(@"""game.material:k777777777"" = paint");"""", Unknown),
            (""""Apply(@$"""game.material:k777777777"" = {paint}");"""", Unknown),
            ("""Apply(@"paint = ""game.material:k777777777"" now");""", Unknown),
            (""""Apply(@"paint = ""game.material:k777777777""");"""", Unknown),
            (""""Apply(@"""game.material:k777777777""" + rest);"""", Unknown),
        ];
        var (app, client, _) = await OpenAsync(files =>
        {
            files.Clear();
            files["assets/tins.kit"] = "tin/Bob's Red\ntin/24\" Wide";
            files["assets/tins.kit.import"] = "id = \"k666666666\"\n";
            files["src/Game.cs"] = string.Join('\n', lines.Select(static l => l.Code));
            files["src/Game.cs.uid"] = "id = \"g444444444\"\n";
        });
        await using var __ = app;

        var broken = (await CallAsync(client, "asset.broken_refs", []))["broken"]!.AsArray();

        Assert.Equal(
            lines.Select(static (l, i) => $"{i + 1} {l.Problem}").Where((_, i) => lines[i].Problem is not null),
            broken.Select(static b => $"{b!["line"]} {b["reason"]} {b["ref"]}"));
    }

    [Theory]
    [InlineData("asset.release", "ref", "game.material:m111111112")]
    [InlineData("asset.referrers", "ref", "game.material:m111111112")]
    [InlineData("asset.unreferenced", "kind", "game.materiel")]
    public async Task AskingAboutAnAssetOrKindThereIsNotIsRefused(string method, string key, string name)
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        await LoadedAsync(app, "game.material:m111111111");

        var err = await RefusedAsync(client, method, new() { [key] = name }, IcicleErrorCodes.UnknownName);

        Assert.Equal(key, err.Path);
        Assert.NotEmpty(err.Candidates!);
        if (method == "asset.release") await RefusedAsync(client, method, new() { [key] = name, ["cascade"] = true }, IcicleErrorCodes.UnknownName);
    }

    private static IEnumerable<string> Names(JsonNode? list) => list!.AsArray().Select(static n => n!.GetValue<string>());
}
