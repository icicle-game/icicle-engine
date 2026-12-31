using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using static Icicle.Core.Tests.AssetWriteTests;

namespace Icicle.Core.Tests;

/// <summary>What the <c>asset.*</c> methods tell of an App's files and Assets, over the same Project as <see cref="AssetWriteTests"/>.</summary>
public sealed class AssetReadTests
{
    private static async Task<IcicleError> RefusedAsync(ProtocolClient client, string method, JsonObject args, string code)
    {
        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync(method, args));
        Assert.Equal(code, err.Code);
        return err;
    }

    [Theory]
    [InlineData("assets/red.mat", """{"color":"red"}""")]
    [InlineData("m111111111", """{"color":"red"}""")]
    [InlineData("assets/hero.model.import", """{"scale":2}""")]
    [InlineData("assets/data.json", """{"rows":[1,null]}""")]
    public async Task ADocumentIsReadAsJsonUnlessAnotherEncodingIsAskedFor(string path, string json)
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        files.SetText("assets/data.json", "{ \"rows\": [1, null] }");

        var read = await CallAsync(client, "asset.read", new() { ["path"] = path });

        Assert.Equal(json, read["json"]!.ToJsonString());
        Assert.False(read.ContainsKey("text"));
    }

    [Fact]
    public async Task AFileIsReadAsTextOrBytesWhenAskedFor()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;

        Assert.Equal("one", (await CallAsync(client, "asset.read", new() { ["path"] = "assets/hero.bin", ["encoding"] = "text" }))["text"]!.GetValue<string>());
        Assert.Equal("b25l", (await CallAsync(client, "asset.read", new() { ["path"] = "assets/hero.bin", ["encoding"] = "base64" }))["base64"]!.GetValue<string>());
    }

    [Fact]
    public async Task WhatIsNoDocumentIsNotReadAsJson()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        files.SetText("assets/torn.mat", "color = ");

        await RefusedAsync(client, "asset.read", new() { ["path"] = "assets/hero.bin" }, IcicleErrorCodes.InvalidParams);
        await RefusedAsync(client, "asset.read", new() { ["path"] = "assets/gone.mat" }, IcicleErrorCodes.UnknownName);
        await RefusedAsync(client, "asset.read", new() { ["path"] = "x999999999" }, IcicleErrorCodes.UnknownName);
        Assert.Contains("assets/torn.mat", (await RefusedAsync(client, "asset.read", new() { ["path"] = "assets/torn.mat" }, IcicleErrorCodes.BadState)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AssetFileListsWhatItsImportMakesAndWhatIsRequestedOfIt()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        await LoadedAsync(app, "game.mesh:h222222222#mesh");

        var file = await CallAsync(client, "asset.file", new() { ["path"] = "assets/hero.model" });

        Assert.Equal("game.model@1", file["importer"]!.GetValue<string>());
        Assert.Equal(2.0, file["settings"]!["scale"]!.GetValue<double>());
        Assert.Equal(["assets/hero.model", "assets/hero.bin"], file["dependencies"]!.AsArray().Select(static d => d!.GetValue<string>()));
        Assert.Equal(
            """[{"ref":"game.mesh:h222222222#mesh","path":"assets/hero.model#mesh","kind":"game.mesh","state":"ready"},{"ref":"game.material:h222222222#body","path":"assets/hero.model#body","kind":"game.material"}]""",
            file["assets"]!.ToJsonString());

        // An import that fails still tells of the Assets requested of the file.
        await files.RemoveAsync("assets/hero.bin");
        var failed = await CallAsync(client, "asset.file", new() { ["path"] = "assets/hero.model" });
        Assert.Contains("assets/hero.bin", failed["error"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("game.mesh:h222222222#mesh", Assert.Single(failed["assets"]!.AsArray())!["ref"]!.GetValue<string>());

        var authored = await CallAsync(client, "asset.file", new() { ["path"] = "m111111111" });
        Assert.Equal("""[{"ref":"game.material:m111111111","path":"assets/red.mat","kind":"game.material"}]""", authored["assets"]!.ToJsonString());
    }

    [Fact]
    public async Task AFileInThePlaceOfADeletedOneHasOnlyItsOwnAssets()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        await LoadedAsync(app, "game.mesh:h222222222#mesh");
        await client.CallAsync("asset.delete", new JsonObject { ["path"] = "assets/hero.model" });
        await client.CallAsync("asset.write", new JsonObject { ["path"] = "assets/hero.model", ["text"] = "next", ["create"] = true });
        var mesh = $"game.mesh:{app.Assets.Index.IdOf("assets/hero.model")}#mesh";
        await LoadedAsync(app, mesh);

        var file = await CallAsync(client, "asset.file", new() { ["path"] = "assets/hero.model" });
        var written = await CallAsync(client, "asset.write", new() { ["path"] = "assets/hero.model", ["text"] = "later" });

        Assert.Equal((mesh, "ready"), Assert.Single(file["assets"]!.AsArray().Where(static a => a!["state"] is not null)
            .Select(static a => (a!["ref"]!.GetValue<string>(), a["state"]!.GetValue<string>()))));
        Assert.Equal(mesh, Assert.Single(written["reloaded"]!.AsArray())!["ref"]!.GetValue<string>());
    }

    // Imports a file to a mesh of its text once the hold for its speed is over.
    private static ImporterDefinition Reel(Func<double, Task> hold) => new(
        id: "game.reel",
        version: 1,
        extensions: [".reel"],
        produces: ["game.mesh"],
        settingsSchema: JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["speed"] = JsonSchemaValidator.NumberSchema() }),
        defaults: new JsonObject { ["speed"] = 1.0 },
        kindOf: static _ => "game.mesh",
        importAsync: async ctx =>
        {
            await hold(ctx.Settings.Number("speed"));
            return new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["mesh"] = await ctx.ReadAsync(ctx.Path) };
        });

    [Fact]
    public async Task AnImportThatANewerOneOvertookTellsNothingOfItself()
    {
        var held = new TaskCompletionSource();
        var (app, client, files) = await StartAsync(more: Reel(speed => speed == 5 ? held.Task : Task.CompletedTask));
        await using var _ = app;
        files.SetText("assets/a.reel", "a");
        await LoadedAsync(app, "game.mesh:assets/a.reel#mesh");

        foreach (var speed in new JsonNode?[] { 5.0, null })
            await client.CallAsync("asset.configure", new JsonObject { ["path"] = "assets/a.reel", ["patch"] = new JsonObject { ["speed"] = speed } });
        held.SetResult();
        await app.Assets.SettledAsync();

        var info = app.Assets.GetEntries("game.mesh").Single();
        Assert.Equal("""{"speed":1}""", info.Import!.Settings!.ToJsonString());
    }

    [Fact]
    public async Task AnImportThatEndsBetweenAReleaseAndTheNextRequestIsKnownWithTheAssetItMade()
    {
        var held = new TaskCompletionSource();
        var (app, _, files) = await StartAsync(more: Reel(_ => held.Task));
        await using var __ = app;
        files.SetText("assets/a.reel", "a");
        const string mesh = "game.mesh:assets/a.reel#mesh";
        app.Assets.Load(mesh);

        Assert.True(app.Assets.Release(mesh));
        held.SetResult();
        await app.Assets.SettledAsync();
        await LoadedAsync(app, mesh);

        Assert.Equal(["assets/a.reel"], app.Assets.GetInfo(mesh)!.Import!.Reads);
    }

    [Fact]
    public async Task AssetInfoSaysWhereTheFileIsWhatMadeTheAssetAndWhetherARequestIsPending()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        Task<JsonObject> InfoAsync() => CallAsync(client, "asset.info", new() { ["ref"] = "game.mesh:assets/hero.model#mesh" });

        app.Assets.Load("game.mesh:h222222222#mesh");
        await app.Assets.SettledAsync();
        Assert.True((await InfoAsync())["pending"]!.GetValue<bool>());

        app.Step(0);
        var info = await InfoAsync();
        Assert.False(info["pending"]!.GetValue<bool>());
        Assert.Equal("ready", info["state"]!.GetValue<string>());
        Assert.Equal("assets/hero.model#mesh", info["path"]!.GetValue<string>());
        Assert.Equal("h222222222", info["id"]!.GetValue<string>());
        Assert.Equal("game.model@1", info["importer"]!.GetValue<string>());
        Assert.Equal(2.0, info["settings"]!["scale"]!.GetValue<double>());
        Assert.Equal(["assets/hero.model", "assets/hero.bin"], info["dependencies"]!.AsArray().Select(static d => d!.GetValue<string>()));
        Assert.Equal(["mesh", "body"], info["subAssets"]!.AsArray().Select(static d => d!.GetValue<string>()));

        app.Assets.Reload("game.mesh:h222222222#mesh");
        info = await InfoAsync();
        Assert.True(info["pending"]!.GetValue<bool>());
        Assert.Equal("ready", info["state"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("game.material:assets/red.mat", """{"ref":"game.material:m111111111","kind":"game.material","id":"m111111111","path":"assets/red.mat"}""")]
    [InlineData("assets/red.mat", """{"ref":"game.material:m111111111","kind":"game.material","id":"m111111111","path":"assets/red.mat"}""")]
    [InlineData("m111111111", """{"ref":"game.material:m111111111","kind":"game.material","id":"m111111111","path":"assets/red.mat"}""")]
    [InlineData("h222222222#mesh", """{"id":"h222222222","path":"assets/hero.model#mesh"}""")]
    [InlineData("game.mesh:h222222222#mesh", """{"ref":"game.mesh:h222222222#mesh","kind":"game.mesh","id":"h222222222","path":"assets/hero.model#mesh"}""")]
    [InlineData("game.material:x999999999", """{"ref":"game.material:x999999999","kind":"game.material","id":"x999999999"}""")]
    public async Task ResolvingTakesAReferenceOrABareIdOrPath(string given, string expected)
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;

        Assert.Equal(expected, (await CallAsync(client, "asset.resolve", new() { ["ref"] = given })).ToJsonString());
    }

    [Fact]
    public async Task ResolvingAnIdWhoseFileIsGoneSaysWhereItWas()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        await files.RemoveAsync("assets/red.mat");

        var gone = await CallAsync(client, "asset.resolve", new() { ["ref"] = "m111111111" });

        Assert.Equal("""{"id":"m111111111","lastPath":"assets/red.mat"}""", gone.ToJsonString());
        await RefusedAsync(client, "asset.resolve", new() { ["ref"] = "../red.mat" }, IcicleErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task APreviewThatCannotBeUsedIsRefusedAndChangesNothing()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        var handle = await LoadedAsync(app, "game.material:m111111111");

        var bad = await RefusedAsync(client, "asset.preview", new() { ["ref"] = "game.material:m111111111", ["json"] = new JsonObject { ["color"] = "none" } }, IcicleErrorCodes.InvalidParams);
        await RefusedAsync(client, "asset.preview", new() { ["ref"] = "game.material:h222222222#body", ["json"] = new JsonObject() }, IcicleErrorCodes.InvalidParams);
        await RefusedAsync(client, "asset.preview", new() { ["ref"] = "game.mesh:m111111111", ["json"] = new JsonObject() }, IcicleErrorCodes.InvalidParams);

        Assert.Contains("needs a color", bad.Message, StringComparison.Ordinal);
        app.Step(0);
        Assert.Equal(AssetState.Ready, app.Assets.GetState(handle));
        Assert.Contains("red", app.Assets.GetData<string>(handle), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APatchPreviewsWhatChangedSinceThePreviewBeforeIt()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        var flat = new TerrainField(64);
        files.SetText("assets/hill.terrain", TomlCodec.Emit(flat.ToJson()));
        const string hill = "icicle.terrain:assets/hill.terrain";
        await RefusedAsync(client, "asset.preview", new() { ["ref"] = hill, ["patch"] = new JsonObject() }, IcicleErrorCodes.InvalidParams);
        var handle = await LoadedAsync(app, hill);

        // Both arrive before a Step takes the first.
        var one = flat.Raise(new(8f, 8f), 3f, 1f);
        var two = one.Raise(new(-8f, -8f), 3f, 2f);
        await CallAsync(client, "asset.preview", new() { ["ref"] = hill, ["patch"] = one.ChangesFrom(flat) });
        await CallAsync(client, "asset.preview", new() { ["ref"] = hill, ["patch"] = two.ChangesFrom(one) });
        app.Step(0);

        var now = app.Assets.GetData<TerrainField>(handle)!;
        Assert.Equal((1f, 2f), (now[8, 8], now[-8, -8]));
        var bad = new JsonObject { ["blocks"] = new JsonObject { ["7,7"] = new JsonObject { ["heights"] = 1.0 } } };
        Assert.Contains("7,7", (await RefusedAsync(client, "asset.preview", new() { ["ref"] = hill, ["patch"] = bad }, IcicleErrorCodes.InvalidParams)).Message, StringComparison.Ordinal);
        await RefusedAsync(client, "asset.preview", new() { ["ref"] = "game.material:m111111111", ["patch"] = new JsonObject() }, IcicleErrorCodes.InvalidParams);
        await RefusedAsync(client, "asset.preview", new() { ["ref"] = hill }, IcicleErrorCodes.InvalidParams);
    }

    [Fact]
    public async Task JobsCountTheRunningBatchAndNameWhatFailedInIt()
    {
        var decoding = new TaskCompletionSource();
        var slow = AssetKindDefinition.DefineAsync<string>("game.slow", async (bytes, _) =>
        {
            await decoding.Task;
            return Encoding.UTF8.GetString(bytes);
        }, extensions: [".slow"]);
        var (app, client, files) = await StartAsync(more: slow);
        await using var _ = app;
        files.SetText("assets/a.slow", "a");
        async Task<string> JobsAsync() => (await CallAsync(client, "asset.jobs", [])).ToJsonString();

        app.Assets.Load("game.slow:assets/a.slow");
        app.Assets.Load("game.mesh:h222222222#mesh");
        app.Assets.Load("game.material:assets/gone.mat");
        for (var i = 0; i < 400 && !(await JobsAsync()).StartsWith("""{"importing":0,"baking":1,"done":2""", StringComparison.Ordinal); i++) await Task.Delay(5);
        var running = JsonNode.Parse(await JobsAsync())!;
        Assert.Equal(2, running["done"]!.GetValue<int>());
        Assert.Equal("assets/gone.mat", Assert.Single(running["failed"]!.AsArray())!["path"]!.GetValue<string>());
        Assert.NotEmpty(running["failed"]![0]!["error"]!.GetValue<string>());

        // The batch ends with its last load; what failed in it stays until the next one starts.
        decoding.SetResult();
        await app.Assets.SettledAsync();
        var over = JsonNode.Parse(await JobsAsync())!;
        Assert.Equal(0, over["done"]!.GetValue<int>());
        Assert.Single(over["failed"]!.AsArray());
        app.Assets.Reload("game.material:m111111111");
        await app.Assets.SettledAsync();
        Assert.Equal("""{"importing":0,"baking":0,"done":0,"failed":[]}""", await JobsAsync());
    }

    [Fact]
    public async Task KindsAndImportersTellTheLookTheyDeclare()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;

        var kind = (await CallAsync(client, "asset.kinds", []))["kinds"]!.AsArray().Single(static k => k!["id"]!.GetValue<string>() == "game.material")!;
        var importer = (await CallAsync(client, "asset.importers", []))["importers"]!.AsArray().Single(static k => k!["id"]!.GetValue<string>() == "game.model")!;

        Assert.Equal("""{"label":"Paint","icon":"brush","hue":"material"}""", kind["look"]!.ToJsonString());
        Assert.Equal("""{"label":"Model","icon":"cube","hue":"mesh"}""", importer["look"]!.ToJsonString());
    }

    [Fact]
    public async Task FilesAreListedByPrefix()
    {
        var (app, client, files) = await StartAsync();
        await using var _ = app;
        files.SetText("other/blue.mat", "color = \"blue\"\n");

        var listed = await CallAsync(client, "asset.list", new() { ["prefix"] = "other/" });

        Assert.Equal("""[{"path":"other/blue.mat","kind":"game.material"}]""", listed["files"]!.ToJsonString());
    }
}
