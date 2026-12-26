using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class JsonFieldsTests
{
    private static readonly JsonFields Fields = new(
        JsonNode.Parse("""{"text":"a","half":1.5,"count":4.0,"big":4294967296,"huge":1e300,"flag":true,"none":null,"numbers":[1,"b"],"inner":{"count":"c"},"parts":[{"at":1},{"at":{}}],"rows":[[1,2],[3,4.5]],"ragged":[[1,2],[3]]}""")!.AsObject(),
        JsonNode.Parse("""{"properties":{"left":{"default":7},"none":{"default":7},"parts":{"items":{"properties":{"left":{"default":8}}}},"inner":{"properties":{"left":{"default":9}}}}}""")!.AsObject(),
        "at");

    public static TheoryData<Func<JsonFields, object?>, string, string> WrongReads() => new()
    {
        { static f => f.String("count"), "at.count", "must be a string" },
        { static f => f.StringOrNull("flag"), "at.flag", "must be a string" },
        { static f => f.Bool("text"), "at.text", "must be true or false" },
        { static f => f.Number("text"), "at.text", "must be a finite number" },
        { static f => f.Integer("half"), "at.half", "must be a 32-bit integer" },
        { static f => f.IntegerOrNull("big"), "at.big", "must be a 32-bit integer" },
        { static f => f.Long("huge"), "at.huge", "must be a 64-bit integer" },
        { static f => f.Numbers("text"), "at.text", "must be an array" },
        { static f => f.Numbers("numbers"), "at.numbers[1]", "must be a finite number" },
        { static f => f.Float("huge"), "at.huge", "must be a finite 32-bit number" },
        { static f => f.FloatOrNull("text"), "at.text", "must be a finite 32-bit number" },
        { static f => f.Floats("numbers", 3), "at.numbers", "must have 3 numbers" },
        { static f => f.FloatsOrNull("numbers", 2), "at.numbers[1]", "must be a finite 32-bit number" },
        { static f => f.FloatRows("numbers", 2), "at.numbers[0]", "must be an array" },
        { static f => f.FloatRows("ragged", 2), "at.ragged[1]", "must have 2 numbers" },
        { static f => f.StringsOrNull("numbers"), "at.numbers[0]", "must be a string" },
        { static f => f.Object("numbers"), "at.numbers", "must be an object" },
        { static f => f.Objects("numbers"), "at.numbers[0]", "must be an object" },
        { static f => f.Object("inner").Number("count"), "at.inner.count", "must be a finite number" },
        { static f => f.Objects("parts")[1].Number("at"), "at.parts[1].at", "must be a finite number" },
        { static f => f.String("missing"), "at.missing", "is required" },
        { static f => f.Integer("none"), "at.none", "is required" },
    };

    [Theory]
    [MemberData(nameof(WrongReads))]
    public void AReadThatFailsNamesThePathAndTheReason(Func<JsonFields, object?> read, string path, string why)
    {
        var error = Assert.Throws<IcicleError>(() => read(Fields));
        Assert.Equal((IcicleErrorCodes.InvalidParams, path, $"Invalid params: \"{path}\" {why}."), (error.Code, error.Path, error.Message));
    }

    [Fact]
    public void AFieldReadsAsItsValueOrTheDefaultOfItsSchemaWhenLeftOut()
    {
        Assert.Equal((7, false), (Fields.Integer("left"), Fields.Has("none")));
        Assert.Null(Fields.IntegerOrNull("none"));
        Assert.Equal((9, 8), (Fields.Object("inner").Integer("left"), Fields.Objects("parts")[0].Integer("left")));
        Assert.DoesNotContain("left", Fields.Names);
        Assert.Equal((4, 4_294_967_296L, 1.5f), (Fields.Integer("count"), Fields.Long("big"), Fields.Float("half")));
        Assert.Equal([[1f, 2f], [3f, 4.5f]], Fields.FloatRows("rows", 2));
    }

    [Fact]
    public void AMethodWhoseDefaultItsOwnSchemaRefusesCannotBeRegistered()
    {
        var method = InspectionMethodDefinition.DefineSync("game.ping", "Ping.", InspectionEffect.Read,
            JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["times"] = JsonSchemaValidator.IntegerSchema(1).WithDefault(0) }),
            JsonSchemaValidator.OpenObjectSchema(), static (p, _) => new JsonObject { ["times"] = p.Integer("times") });
        var error = Assert.ThrowsAny<Exception>(() => App.Create(new AppOptions([InspectionPlugin.Instance, new PluginDefinition("game.ping", register: [method])])));
        Assert.Contains("the default of its param \"times\" must be >= 1", error.Message);
    }
}
