using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class SchemaTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Vec2Pair
    {
        public float X;
        public float Y;
    }

    [Fact]
    public void TwoFieldsOfOneNameAreRefused() =>
        Assert.StartsWith("Two fields have the name \"speed\".", Assert.Throws<ArgumentException>(static () => ComponentSchema.Create(("speed", FieldSchema.F32), ("speed", FieldSchema.U32))).Message, StringComparison.Ordinal);

    [Fact]
    public void AComponentThatRequiresOneStillBeingMadeIsRefused() =>
        Assert.StartsWith("\"test.Lock\" requires a Component that requires it, or itself.",
            Assert.Throws<ArgumentException>(static () => ComponentDefinition.DefineTag("test.Lock", requires: [null!])).Message, StringComparison.Ordinal);

    [Fact]
    public void JsonSchemaMinimumAndMaximumCompareLargeIntegersWithoutDoubleRounding()
    {
        const long twoTo53 = 9_007_199_254_740_992L;
        const long twoTo53Plus1 = 9_007_199_254_740_993L;

        // In-memory JsonValue<long>: 2^53 vs 2^53 + 1 collapse to the same IEEE-754 double.
        var min2p53Plus1 = new JsonObject { ["type"] = "integer", ["minimum"] = twoTo53Plus1 };
        var missMin = JsonSchemaValidator.Validate(JsonValue.Create(twoTo53), min2p53Plus1);
        Assert.NotNull(missMin);
        Assert.Contains("9007199254740993", missMin.Message, StringComparison.Ordinal);
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53Plus1), min2p53Plus1));

        var max2p53 = new JsonObject { ["type"] = "integer", ["maximum"] = twoTo53 };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53Plus1), max2p53));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53), max2p53));

        // Parsed JsonElement nodes (wire JSON path).
        var parsedMinSchema = (JsonObject)JsonNode.Parse("""{"type":"integer","minimum":9007199254740993}""")!;
        Assert.NotNull(JsonSchemaValidator.Validate(JsonNode.Parse("9007199254740992"), parsedMinSchema));
        Assert.Null(JsonSchemaValidator.Validate(JsonNode.Parse("9007199254740993"), parsedMinSchema));

        // long.MaxValue - 1 vs long.MaxValue (both round to 2^63 in double).
        var minLongMax = new JsonObject { ["type"] = "integer", ["minimum"] = long.MaxValue };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(long.MaxValue - 1), minLongMax));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(long.MaxValue), minLongMax));

        var maxLongMaxMinus1 = new JsonObject { ["type"] = "integer", ["maximum"] = long.MaxValue - 1 };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(long.MaxValue), maxLongMaxMinus1));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(long.MaxValue - 1), maxLongMaxMinus1));

        // long.MaxValue vs (ulong)long.MaxValue + 1 (2^63).
        var maxLongMax = new JsonObject { ["type"] = "integer", ["maximum"] = long.MaxValue };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create((ulong)long.MaxValue + 1UL), maxLongMax));
        Assert.NotNull(JsonSchemaValidator.Validate(JsonNode.Parse("9223372036854775808"), maxLongMax));
        Assert.Null(JsonSchemaValidator.Validate(JsonNode.Parse("9223372036854775807"), maxLongMax));

        // Negative boundary: long.MinValue vs long.MinValue + 1.
        var minLongMinPlus1 = new JsonObject { ["type"] = "integer", ["minimum"] = long.MinValue + 1 };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(long.MinValue), minLongMinPlus1));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(long.MinValue + 1), minLongMinPlus1));

        // ulong.MaxValue - 1 vs ulong.MaxValue.
        var minUlongMax = new JsonObject { ["type"] = "integer", ["minimum"] = ulong.MaxValue };
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(ulong.MaxValue - 1UL), minUlongMax));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(ulong.MaxValue), minUlongMax));

        // Mixed double vs exact integer: 2^63 as double exceeds long.MaxValue; 2^53 + 1 exceeds 2^53.0.
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(9_223_372_036_854_775_808.0), new JsonObject { ["maximum"] = long.MaxValue }));
        Assert.NotNull(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53Plus1), new JsonObject { ["maximum"] = (double)twoTo53 }));
        Assert.Null(JsonSchemaValidator.Validate(JsonValue.Create(twoTo53), new JsonObject { ["maximum"] = (double)twoTo53 }));

        // Decimal underflow number (1e-29) is still strictly greater than 0.
        var parsedTiny = JsonNode.Parse("1e-29");
        Assert.Null(JsonSchemaValidator.Validate(parsedTiny, new JsonObject { ["minimum"] = 0 }));
        Assert.NotNull(JsonSchemaValidator.Validate(parsedTiny, new JsonObject { ["maximum"] = 0 }));
        Assert.Null(JsonSchemaValidator.Validate(parsedTiny, new JsonObject { ["exclusiveMinimum"] = 0 }));
        Assert.Equal("must be > 0", JsonSchemaValidator.Validate(JsonNode.Parse("0.0"), new JsonObject { ["exclusiveMinimum"] = 0 })?.Message);
    }

    [Fact]
    public void ColumnViewGetRefMutatesInPlaceAndRejectsXorMaskedColumns()
    {
        var unmasked = ComponentDefinition.Define(
            "test.UnmaskedPair",
            ComponentSchema.Create(
                ("x", FieldSchema.F32),
                ("y", FieldSchema.F32)));
        var masked = ComponentDefinition.Define(
            "test.MaskedPair",
            ComponentSchema.Create(
                ("x", FieldSchema.F32.Default(1f)),
                ("y", FieldSchema.F32.Default(2f))));

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
        rb.Add("test", ComponentDefinition.Kind, unmasked);
        rb.Add("test", ComponentDefinition.Kind, masked);
        using var world = new World(rb.Build());

        var e0 = world.Spawn(unmasked.Init(("x", 1.5f), ("y", -2.5f)));
        var e1 = world.Spawn(unmasked.Init(("x", 10f), ("y", 20f)));
        var eMasked = world.Spawn(masked.Init());

        world.Query(new QuerySpec([QueryTerm.Write(unmasked)])).ForEachChunk((chunk, from, to) =>
        {
            Assert.True(chunk.TryGetColumn(unmasked, out var col));
            for (var r = from; r < to; r++)
            {
                ref var pair = ref col.GetRef<Vec2Pair>(r);
                pair.X *= 2f;
                pair.Y += 5f;
            }
            Assert.Throws<IndexOutOfRangeException>(() => col.GetRef<Vec2Pair>(-1));
            Assert.Throws<IndexOutOfRangeException>(() => col.GetRef<Vec2Pair>(chunk.Capacity));
        });

        var r0 = world.Get(e0, unmasked)!;
        Assert.Equal(3f, (float)r0["x"]!);
        Assert.Equal(2.5f, (float)r0["y"]!);
        var r1 = world.Get(e1, unmasked)!;
        Assert.Equal(20f, (float)r1["x"]!);
        Assert.Equal(25f, (float)r1["y"]!);

        world.Query(new QuerySpec([QueryTerm.Read(masked)])).ForEachChunk((chunk, _, _) =>
        {
            Assert.True(chunk.TryGetColumn(masked, out var col));
            Assert.Throws<InvalidOperationException>(() => col.GetRef<Vec2Pair>(0));
        });

        Assert.True(world.Alive(eMasked));
    }
}
