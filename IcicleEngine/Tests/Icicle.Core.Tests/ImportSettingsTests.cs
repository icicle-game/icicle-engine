using System.Text;
using System.Text.Json.Nodes;

namespace Icicle.Core.Tests;

public sealed class ImportSettingsTests
{
    private static ImporterDefinition Importer(Action<JsonFields> read) => new(
        id: "test.settings",
        version: 1,
        extensions: [".bin"],
        produces: ["test.blob"],
        importAsync: ctx =>
        {
            read(ctx.Settings);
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
                ["flag"] = new JsonObject { ["type"] = "boolean" },
                ["weights"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                ["names"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" } },
                ["parts"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" } },
                ["untyped"] = new JsonObject(),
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
        JsonFields? s = null;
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
        Assert.True(s.Bool("flag"));
        Assert.Equal([1.0, 2.5], s.Numbers("weights"));
        Assert.Equal("b", s.Object("names").String("a"));
        Assert.Equal(1.0, Assert.Single(s.Objects("parts")).Number("weight"));
    }

    [Fact]
    public async Task AKeyLeftOutReadsTheImporterDefaultOrNothing()
    {
        JsonFields? s = null;
        await ImportAsync(Importer(v => s = v), sidecar: null);

        Assert.Equal(2.0, s!.Number("scale"));
        Assert.Equal(0.5, s.NumberOrNull("offset"));
        Assert.Null(s.IntegerOrNull("count"));
        Assert.Null(s.BoolOrNull("flag"));
        Assert.Null(s.NumbersOrNull("weights"));
        Assert.Null(s.ObjectOrNull("names"));
        Assert.Null(s.ObjectsOrNull("parts"));
        Assert.Equal("Import Setting \"weights\" is required.", Assert.Throws<InvalidOperationException>(() => s.Numbers("weights")).Message);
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

    [Theory]
    [InlineData("untyped = nan\n", "untyped")]
    [InlineData("untyped = { a = [1, inf] }\n", "untyped.a[1]")]
    public async Task ANonFiniteNumberUnderAKeyWithoutADeclaredTypeIsRejectedNamingTheKeyBeforeTheImporterRuns(string sidecar, string key)
    {
        var ran = false;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ImportAsync(Importer(_ => ran = true), sidecar));

        Assert.StartsWith($"Import Settings of \"a.bin\" are invalid: \"{key}\" is ", ex.Message);
        Assert.False(ran);
    }
}
