using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Fields;
using Icicle.Editor.Inspector;
using Icicle.Editor.Selection;
using Xunit;

namespace Icicle.Editor.Tests;

public sealed class FieldShapeTests
{
    private static readonly EntityIndex Index = new([5UL], [], [], [], new() { [5UL] = "lamp" }, new() { ["lamp"] = 5UL }, new() { [5UL] = [] });

    /// <summary>Shapes with values as they are kept, and the text of each.</summary>
    private static readonly (FieldShape Shape, string Kept, string Text)[] Samples =
    [
        (new NumberFieldShape(NumberSpec.Default), "0.25", "0.25"),
        (new NumberFieldShape(NumberSpec.Default), "-1e-7", "-1e-7"),
        (new NumberFieldShape(NumberSpec.Default), "12345.678", "12345.678"),
        (new NumberFieldShape(new NumberSpec(Integer: true)), "3", "3"),
        (NumberFieldShape.Of(new NumberSpec(Unit: "rad")), "0.7853982", "45"),
        (NumberFieldShape.Of(new NumberSpec(Unit: "rad", Max: 1.56)), "1.56", "89.381416"),
        (new VectorFieldShape(3, new(NumberSpec.Default)), "[1,-2.5,0]", "1, -2.5, 0"),
        (new VectorFieldShape(2, NumberFieldShape.Of(new NumberSpec(Unit: "rad/s"))), "[3.1415927,-0.5235988]", "180, -30"),
        (new RotationFieldShape(), "[0,0.70710678,0,0.70710678]", "0, 90, 0"),
        (new RotationFieldShape(), "[0,0.28652456,0,0.9580729]", "0, 33.3, 0"),
        (new RotationFieldShape(), "[0.18301271,0.6830127,-0.18301271,0.6830127]", "30, 90, 0"),
        (new RotationFieldShape(), "[0.18301271,-0.6830127,0.18301271,0.6830127]", "30, -90, 0"),
        (new ColorFieldShape(Alpha: true, Linear: true), "[1,0.21404114,0,0.5]", "1, 0.5, 0, 0.5"),
        (new ColorFieldShape(Alpha: false, Linear: true), "[4,0.21404114,0]", "1.8247963, 0.5, 0, 1"),
        (new ColorFieldShape(Alpha: false, Linear: false), "[1,0.5,0]", "1, 0.5, 0, 1"),
        (new EnumFieldShape(["soft", "hard"]), "\"hard\"", "hard"),
        (new FlagsFieldShape([("loop", 1L), ("high", 1L << 31)]), "2147483649", "2147483649"),
        (new BoolFieldShape(), "true", "true"),
        (new BoolFieldShape(Number: true), "1", "true"),
        (new StringFieldShape(), "\" two words \"", " two words "),
        (new AssetFieldShape("icicle.mesh"), "\"icicle.mesh:cave.glb#mesh/Rock\"", "icicle.mesh:cave.glb#mesh/Rock"),
        (new EntityFieldShape(static () => Index), "5", "lamp"),
        (new EntityFieldShape(), "5", "#5"),
        (new NameFieldShape("icicle.Transform"), "\"hero\"", "hero"),
        (new NamesFieldShape(), """["hero","thief"]""", "hero, thief"),
        (new GroupFieldShape([new("radius", "Radius", null, new NumberFieldShape(NumberSpec.Default))]), """{"radius":0.5}""", """{"radius":0.5}"""),
        (new JsonFieldShape(), "\"auto\"", "auto"),
        (new JsonFieldShape(), "\"4\"", "\"4\""),
        (new JsonFieldShape(), """[1,{"a":null}]""", """[1,{"a":null}]"""),
    ];

    /// <summary>A shape that is added needs a sample, and then it can be copied and pasted.</summary>
    [Fact]
    public void AValueOfEveryShapeIsTheSameAfterItWasCopiedAndPasted()
    {
#pragma warning disable IL2026 // Test assemblies are not trimmed.
        Assert.Empty(typeof(FieldShape).Assembly.GetTypes().Where(static type => type.IsSubclassOf(typeof(FieldShape))).Except(Samples.Select(static sample => sample.Shape.GetType())));
#pragma warning restore IL2026
        foreach (var (shape, kept, text) in Samples)
        {
            var value = JsonNode.Parse(kept);
            Assert.Equal((shape, text), (shape, shape.Text(shape.Shown(value))));
            AssertSame(shape, value, shape.Kept(shape.Parse(text)));
            AssertSame(shape, value, shape.Kept(shape.Seen(value)));
            AssertSame(shape, shape.Zero, shape.Kept(shape.Parse(shape.Text(shape.Shown(shape.Zero)))));
        }
    }

    // As exactly as a World keeps its numbers.
    private static void AssertSame(FieldShape shape, JsonNode? expected, JsonNode? actual) =>
        Assert.True(Same(expected, actual), $"{shape}: {expected?.ToJsonString()} came back as {actual?.ToJsonString()}");

    private static bool Same(JsonNode? a, JsonNode? b) => (a, b) switch
    {
        (JsonArray one, JsonArray two) => one.Count == two.Count && one.Zip(two).All(static pair => Same(pair.First, pair.Second)),
        (JsonValue one, JsonValue two) when JsonNodeHelpers.TryGetDouble(one, out var x) && JsonNodeHelpers.TryGetDouble(two, out var y) => (float)x == (float)y,
        // No reference is kept as none or as an empty one.
        (JsonValue one, null) => JsonNodeHelpers.TryGetString(one, out var text) && text.Length == 0,
        _ => JsonNode.DeepEquals(a, b),
    };

    [Fact]
    public void ANumberThatIsCopiedAndPastedIsTheSameFloatToTheLastBit()
    {
        var random = new Random(1);
        for (var i = 0; i < 2000; i++)
        {
            var number = (float)(Math.Pow(10.0, random.NextDouble() * 8.0 - 4.0) * (random.Next(2) * 2 - 1));
            AssertComesBack(new NumberFieldShape(NumberSpec.Default), number);
            AssertComesBack(new NumberFieldShape(new(Unit: "°"), Radians: true), number);
            AssertComesBack(new ColorFieldShape(Alpha: false, Linear: true), Math.Abs(number), random.NextSingle(), random.NextSingle());
            // A turn about one axis, by tenths of a degree.
            var (sin, cos) = Math.SinCos(random.Next(-899, 900) / 10.0 * Math.PI / 360.0);
            var axis = random.Next(3);
            AssertComesBack(new RotationFieldShape(), axis == 0 ? (float)sin : 0f, axis == 1 ? (float)sin : 0f, axis == 2 ? (float)sin : 0f, (float)cos);
        }

        static void AssertComesBack(FieldShape shape, params float[] numbers)
        {
            JsonNode kept = numbers is [var only] ? JsonValue.Create(ValueCodec.ShortestF32(only)) : JsonNodeHelpers.ArrayOf(numbers.Select(ValueCodec.ShortestF32));
            AssertSame(shape, kept, shape.Kept(shape.Parse(shape.Text(shape.Shown(kept)))));
        }
    }

    [Fact]
    public void AWordWhereAShapeHasNoneIsShownAsItIs() =>
        Assert.All(Samples, static sample => Assert.Equal("west", sample.Shape.Text(sample.Shape.Shown("west"))));

    [Theory]
    [InlineData(typeof(NumberFieldShape), "much", "it takes a number")]
    [InlineData(typeof(VectorFieldShape), "1, 2", "it takes 3 numbers separated by commas")]
    [InlineData(typeof(ColorFieldShape), "1, NaN, 0", "it takes 3 numbers separated by commas")]
    [InlineData(typeof(EnumFieldShape), "Hard", "it takes one of soft, hard")]
    [InlineData(typeof(FlagsFieldShape), "loop", "it takes the sum of what is on: 1 for loop, 2147483648 for high")]
    [InlineData(typeof(BoolFieldShape), "yes", "it takes true or false")]
    [InlineData(typeof(EntityFieldShape), "ghost", "no Entity has this name")]
    public void ATextThatSaysNoValueIsRefusedWithWhatTheFieldTakes(Type shape, string text, string why) =>
        Assert.Equal(why, Assert.Throws<FormatException>(() => Samples.First(sample => sample.Shape.GetType() == shape).Shape.Parse(text)).Message);

    /// <summary>Of the many angles that make one rotation at a pole any may be shown, but none that make another one.</summary>
    [Fact]
    public void TheAnglesThatAreShownMakeTheSameRotationAlsoAtThePolesAndBesideThem()
    {
        var shape = new RotationFieldShape();
        foreach (var y in new[] { -90.0, -89.9999, -89.99, -89.0, -45.0, 0.0, 45.0, 89.0, 89.99, 89.9999, 90.0 })
        // No rotation of another test: the angles that are kept here are remembered for all.
        foreach (var x in new[] { -179.0, -79.0, 0.0, 12.345, 41.0, 150.0 })
        foreach (var z in new[] { -170.5, -66.25, 7.75, 25.1, 133.0 })
        {
            var q = About(Vector3.UnitZ, z) * About(Vector3.UnitY, y) * About(Vector3.UnitX, x);
            var kept = JsonNodeHelpers.ArrayOf(new[] { q.X, q.Y, q.Z, q.W }.Select(ValueCodec.ShortestF32));
            var text = shape.Text(shape.Shown(kept));
            var off = DegreesBetween(kept, shape.Kept(shape.Parse(text)));
            Assert.True(off < 1e-4, $"{x}, {y}, {z} is shown as {text}, which is {off} degrees off");
        }

        static Quaternion About(Vector3 axis, double degrees) => Quaternion.CreateFromAxisAngle(axis, (float)(degrees * Math.PI / 180.0));

        static double DegreesBetween(JsonNode one, JsonNode? other)
        {
            double[] a = Unit(one), b = Unit(other!);
            double Apart(double sign) => Math.Sqrt(a.Zip(b, (x, y) => (x - sign * y) * (x - sign * y)).Sum());
            return 4.0 * Math.Asin(Math.Min(Apart(1.0), Apart(-1.0)) / 2.0) * 180.0 / Math.PI;
        }

        static double[] Unit(JsonNode rotation)
        {
            var q = JsonNodeHelpers.Doubles(rotation, 4)!;
            var length = Math.Sqrt(q.Sum(static part => part * part));
            return [.. q.Select(part => part / length)];
        }
    }

    /// <summary>A Component of a game holds this in a rotation that it gave no value.</summary>
    [Fact]
    public void WhatIsNoRotationIsShownAsNoTurn()
    {
        var shape = new RotationFieldShape();
        Assert.Equal("0, 0, 0", shape.Text(shape.Shown(JsonNodeHelpers.ArrayOf([0.0, 0.0, 0.0, 0.0]))));
    }

    /// <summary>The Entities that are selected show one number for an angle that all have, however steep the others are.</summary>
    [Fact]
    public void AWholeAngleIsSeenAsThatOneBesideAnySteepness()
    {
        foreach (var y in new[] { 0, 30, 45, 60, 75, 80, 85, 88, -89 })
        foreach (var x in new[] { -171, -37, 30, 77, 143 })
        foreach (var z in new[] { -113, -20, 0, 21, 169 })
        {
            var seen = JsonNodeHelpers.Doubles(new RotationFieldShape().Seen(FileOf(x, y, z)), 3)!;
            Assert.True(seen.SequenceEqual([x, y, z]), $"{x}, {y}, {z} is seen as {string.Join(", ", seen)}");
        }

        // As it comes from a file: the angles that are typed are remembered.
        static JsonNode FileOf(double x, double y, double z)
        {
            static (double Sin, double Cos) Half(double degrees) => Math.SinCos(degrees * Math.PI / 360.0);
            var ((sx, cx), (sy, cy), (sz, cz)) = (Half(x), Half(y), Half(z));
            double[] q = [sx * cy * cz - cx * sy * sz, cx * sy * cz + sx * cy * sz, cx * cy * sz - sx * sy * cz, cx * cy * cz + sx * sy * sz];
            return JsonNodeHelpers.ArrayOf(q.Select(static part => ValueCodec.ShortestF32((float)part)));
        }
    }

    /// <summary>At the poles a rotation is made by many angles. Which were typed is known for the last ones only.</summary>
    [Fact]
    public void ARotationShowsTheAnglesThatWereTypedUntilManyOthersWere()
    {
        var shape = new RotationFieldShape();
        string TextOf(JsonNode? kept) => shape.Text(shape.Shown(kept));
        void TypeOthers(int from, int count)
        {
            for (var i = from; i < from + count; i++) shape.Kept(shape.Parse(FormattableString.Invariant($"{1.0 + i * 0.13}, {2.0 + i * 0.07}, 3")));
        }

        var seen = shape.Kept(shape.Parse("10, 90, 30"));
        var left = shape.Kept(shape.Parse("20, 90, 50"));
        Assert.Equal(("10, 90, 30", "20, 90, 50"), (TextOf(seen), TextOf(left)));
        TypeOthers(0, RotationFieldShape.MostRemembered / 2);
        // What is still looked at stays.
        Assert.Equal("10, 90, 30", TextOf(seen));
        TypeOthers(1000, RotationFieldShape.MostRemembered * 2 / 3);
        Assert.Equal("10, 90, 30", TextOf(seen));
        Assert.NotEqual("20, 90, 50", TextOf(left));
    }
}
