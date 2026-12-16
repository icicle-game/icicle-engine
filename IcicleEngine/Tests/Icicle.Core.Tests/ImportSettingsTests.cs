using System.Text;
using System.Text.Json.Nodes;

namespace Icicle.Core.Tests;

public sealed class ImportSettingsTests
{
    private static ImporterDefinition Importer(Action<ImportSettings> read) => new(
        id: "test.settings",
        version: 1,
        extensions: [".bin"],
        produces: ["test.blob"],
        importAsync: ctx =>
        {
            read(ctx.Values);
            return Task.FromResult<IReadOnlyDictionary<string, byte[]>>(new Dictionary<string, byte[]>());
        },
        settingsSchema: new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["scale"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 10 },
                ["offset"] = new JsonObject { ["type"] = "number" },
                ["count"] = new JsonObject { ["type"] = "integer" },
                ["detail"] = new JsonObject
                {
                    ["anyOf"] = new JsonArray(
                        new JsonObject { ["const"] = "auto" },
                        new JsonObject { ["type"] = "integer" }),
                },
                ["flag"] = new JsonObject { ["type"] = "boolean" },
                ["weights"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                ["names"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" } },
                ["parts"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" } },
            },
            ["additionalProperties"] = false,
        },
        defaults: new JsonObject { ["scale"] = 2, ["offset"] = 0.5 });

    private static Task<ImportResult> ImportAsync(ImporterDefinition importer, string? sidecar) =>
        ImportPipeline.ImportAssetAsync(importer, "a.bin", path =>
            path == "a.bin.import" && sidecar is not null
                ? Task.FromResult(Encoding.UTF8.GetBytes(sidecar))
                : throw new NotFoundError(path));

    [Fact]
    public async Task TomlIntegersAndFloatsReadAsTheSchemaTypeTheyPassed()
    {
        ImportSettings? s = null;
        await ImportAsync(Importer(v => s = v), """
            offset = 3
            count = 4.0
            flag = true
            weights = [1, 2.5]
            names = { a = "b" }
            parts = [{ weight = 1 }]
            """);

        Assert.Equal(2.0, s!.Number("scale"));
        Assert.Equal(3.0, s.Number("offset"));
        Assert.Equal(4, s.Integer("count"));
        Assert.Equal(true, s.Bool("flag"));
        Assert.Equal([1.0, 2.5], s.Numbers("weights")!);
        Assert.Equal("b", s.Object("names")!.String("a"));
        Assert.Equal(1.0, Assert.Single(s.Objects("parts")!).Number("weight"));
    }

    [Fact]
    public async Task MissingKeysReadTheImporterDefaultOrNull()
    {
        ImportSettings? s = null;
        await ImportAsync(Importer(v => s = v), sidecar: null);

        Assert.Equal(2.0, s!.Number("scale"));
        Assert.Equal(0.5, s.Number("offset"));
        Assert.Null(s.Integer("count"));
        Assert.Null(s.Bool("flag"));
        Assert.Null(s.Numbers("weights"));
        Assert.Null(s.Object("names"));
        Assert.Null(s.Objects("parts"));
    }

    [Fact]
    public async Task ARequiredReadOfAKeyWithoutAValueThrowsNamingTheKey()
    {
        ImportSettings? s = null;
        await ImportAsync(Importer(v => s = v), "detail = 8\n");

        Assert.Equal(2.0, s!.RequiredNumber("scale"));
        Assert.Contains("\"weights\"", Assert.Throws<InvalidOperationException>(() => s.RequiredNumbers("weights")).Message);
        Assert.Contains("\"detail\"", Assert.Throws<InvalidOperationException>(() => s.RequiredString("detail")).Message);
        Assert.Contains("\"count\"", Assert.Throws<InvalidOperationException>(() => s.RequiredNumber("count")).Message);
    }

    [Fact]
    public async Task AnyOfValueReadsOnlyAsTheTypeItHolds()
    {
        ImportSettings? auto = null, eight = null;
        await ImportAsync(Importer(v => auto = v), "detail = \"auto\"\n");
        await ImportAsync(Importer(v => eight = v), "detail = 8\n");

        Assert.Equal("auto", auto!.String("detail"));
        Assert.Null(auto.Integer("detail"));
        Assert.Equal(8, eight!.Integer("detail"));
        Assert.Null(eight.String("detail"));
    }

    [Fact]
    public async Task OutOfRangeSettingsAreRejectedBeforeTheImporterRuns()
    {
        var ran = false;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ImportAsync(Importer(_ => ran = true), "scale = 11\n"));

        Assert.Equal("Import Settings of \"a.bin\" are invalid: scale must be <= 10.", ex.Message);
        Assert.False(ran);
    }
}
