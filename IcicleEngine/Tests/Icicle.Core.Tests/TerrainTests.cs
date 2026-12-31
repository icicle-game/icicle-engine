using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class TerrainTests
{
    private static TerrainField Reread(TerrainField field) => TerrainField.Parse(TomlCodec.Parse(TomlCodec.Emit(field.ToJson())));

    /// <summary>Hills on hills, which no brush made.</summary>
    private static TerrainField Rolling(int size)
    {
        var field = new TerrainField(size);
        var random = new Random(3);
        for (var i = 0; i < size * size / 200; i++)
            field = field.Raise(new((random.NextSingle() - 0.5f) * size, (random.NextSingle() - 0.5f) * size), 4f + 20f * random.NextSingle(), 6f * random.NextSingle() - 2.5f);
        return field;
    }

    [Fact]
    public void ABrushRaisesASmoothHillAndLeavesTheGroundItWasGivenAsItWas()
    {
        var flat = new TerrainField(64);
        var hill = flat.Raise(new(8f, 4f), radius: 2.5f, amount: 1.5f);
        Assert.Equal(0f, flat[8, 4]);
        Assert.Equal(1.5f, hill[8, 4]);
        // One meter from the middle, t = 0.6 and 3t² − 2t³ = 0.648.
        Assert.Equal(1.5f * 0.648f, hill[7, 4], 1e-5f);
        Assert.Equal(hill[7, 4], hill[9, 4]);
        Assert.Equal(0f, hill[8, 7]);
        Assert.Same(flat, flat.Raise(new(8f, 4f), 2.5f, 0f));
        // A brush may reach past the edge.
        Assert.Equal(1f, flat.Raise(new(-32f, 0f), 5f, 1f)[-32, 0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => hill.Raise(new(float.NaN, 2), 4, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => hill.Raise(Vector2.Zero, 1e9f, 1));
    }

    [Fact]
    public void SmoothingTakesAPeakDownAndLevellingMakesAPlateau()
    {
        var peak = new TerrainField(64).Raise(Vector2.Zero, 1.5f, 9f);
        var smooth = peak.Smooth(Vector2.Zero, 6f, 1f);
        Assert.InRange(smooth[0, 0], 0.5f, 3f);
        Assert.True(smooth[1, 1] > peak[1, 1]);
        var level = Rolling(64).Level(new(10f, 10f), 12f, 3f, 1f);
        Assert.Equal(3f, level[10, 10]);
        for (var i = 0; i < 40; i++) level = level.Level(new(10f, 10f), 12f, 3f, 0.5f);
        Assert.Equal(3f, level[14, 7], 0.02f);
    }

    [Fact]
    public void TheGroundIsReadBetweenItsPointsOnTheTrianglesThatAreDrawn()
    {
        var field = new TerrainField(64).Raise(new(4f, 4f), 1f, 2f);
        Assert.Equal(2f, field.HeightAt(4f, 4f));
        Assert.Equal(1f, field.HeightAt(4f, 4.5f));
        // The edge between two triangles runs from (3, 3) to (4, 4), and from (4, 4) to (5, 5).
        Assert.Equal(1f, field.HeightAt(3.5f, 3.5f));
        Assert.Equal(0f, field.HeightAt(4.5f, 3.5f));
        // Past the last point it goes on level.
        var edge = field.Raise(new(31f, 0f), 1f, 5f);
        Assert.Equal(5f, edge.HeightAt(32f, 0f));
        Assert.Equal(5f, edge.HeightAt(99f, 0f));
    }

    [Fact]
    public void ARayMeetsTheGroundWhereItIsAndMissesPastTheEdge()
    {
        var field = Rolling(128);
        var random = new Random(9);
        for (var i = 0; i < 500; i++)
        {
            var from = new Vector3((random.NextSingle() - 0.5f) * 120f, 60f, (random.NextSingle() - 0.5f) * 120f);
            var to = new Vector3((random.NextSingle() - 0.5f) * 120f, 0f, (random.NextSingle() - 0.5f) * 120f);
            to.Y = field.HeightAt(to.X, to.Z);
            var away = Vector3.Distance(from, to);
            var hit = field.Raycast(from, (to - from) / away);
            Assert.NotNull(hit);
            // A hill may stand in between.
            Assert.True(hit.Value < away + 0.01f, $"{hit} of {away}");
            var at = from + (to - from) / away * hit.Value;
            Assert.Equal(field.HeightAt(at.X, at.Z), at.Y, 0.01f);
        }
        Assert.Equal(10f - field.HeightAt(5.3f, 1.2f), field.Raycast(new(5.3f, 10f, 1.2f), -Vector3.UnitY)!.Value, 1e-3f);
        Assert.Null(field.Raycast(new(70f, 20f, 0f), -Vector3.UnitY));
        Assert.Null(field.Raycast(new(0f, 60f, 0f), Vector3.UnitY));
        Assert.Null(field.Raycast(new(0f, 60f, 0f), Vector3.UnitX));
    }

    [Fact]
    public void AFileHoldsEveryBlockAndHeightsToFourMillimeters()
    {
        var field = Rolling(128);
        var saved = TomlCodec.Emit(field.ToJson());
        var restored = TerrainField.Parse(TomlCodec.Parse(saved));
        Assert.Equal(128, restored.Size);
        for (var z = -64; z < 64; z++)
        for (var x = -64; x < 64; x++) Assert.Equal(MathF.Round(field[x, z] * 256f) / 256f, restored[x, z]);
        Assert.Equal(saved, TomlCodec.Emit(restored.ToJson()));
        Assert.Equal(16, saved.Split("[blocks.").Length - 1);
        Assert.Contains("[blocks.\"-2,-2\"]\nheights = 0.0\n", TomlCodec.Emit(new TerrainField(128).ToJson()), StringComparison.Ordinal);
    }

    /// <summary>What git merges without asking: each side changed other lines, with an unchanged one between.</summary>
    [Fact]
    public void TwoAuthorsWhoWorkInDifferentBlocksChangeLinesApart()
    {
        string[] Lines(TerrainField field) => TomlCodec.Emit(field.ToJson()).Split('\n');
        var flat = new TerrainField(128);
        var (before, one, other) = (Lines(flat), Lines(flat.Raise(new(48f, -48f), 10f, 2f)), Lines(flat.Raise(new(-48f, -16f), 10f, 2f)));
        Assert.Equal(before.Length, one.Length);
        Assert.Equal(before.Length, other.Length);
        var mine = Enumerable.Range(0, before.Length).Single(i => one[i] != before[i]);
        var theirs = Enumerable.Range(0, before.Length).Single(i => other[i] != before[i]);
        Assert.True(Math.Abs(mine - theirs) > 2, $"{mine} and {theirs}");
    }

    [Fact]
    public void ASquareKilometerPaintedAllOverTakesLessThanThreeMegabytes()
    {
        // No brush reaches this: every point differs from its neighbours by up to a hand.
        var field = new TerrainField(1024);
        var random = new Random(1);
        for (var i = 0; i < 1500; i++)
            field = field.Raise(new((random.NextSingle() - 0.5f) * 1024f, (random.NextSingle() - 0.5f) * 1024f), 20f + 100f * random.NextSingle(), 40f * random.NextSingle() - 15f);
        Assert.InRange(TomlCodec.Emit(field.ToJson()).Length, 1_000_000, 3_000_000);
    }

    [Fact]
    public void APatchCarriesOnlyTheBlocksThatChanged()
    {
        var before = Reread(Rolling(256));
        var after = before.Raise(new(0f, 10f), 5f, 1f);
        var patch = after.ChangesFrom(before);
        Assert.Equal(["-1,0", "0,0"], ((JsonObject)patch["blocks"]!).Select(static block => block.Key));
        Assert.Equal(TomlCodec.Emit(after.ToJson()), TomlCodec.Emit(before.Patched(patch).ToJson()));
    }

    [Fact]
    public void TwoGroundsAreComparedWhereSomebodyLooks()
    {
        var before = Rolling(128);
        // Changes 25 to 35 along both, on both sides of a border between blocks.
        var after = before.Raise(new(30f, 30f), 5.5f, 1f);
        Assert.False(after.SameIn(before, 35, 30, 1, 1));
        Assert.False(after.SameIn(before, -200, -200, 400, 400));
        Assert.True(after.SameIn(before, 36, -64, 28, 128));
        Assert.True(after.SameIn(before, -64, -64, 89, 128));
        Assert.True(after.SameIn(before, 100, 100, 5, 5));
        Assert.False(after.SameIn(new TerrainField(64), 0, 0, 1, 1));
        // The same heights read again are no change.
        Assert.True(Reread(after).SameIn(Reread(after), -64, -64, 128, 128));
    }

    [Fact]
    public void AnotherSizeKeepsWhatFitsInTheMiddle()
    {
        var field = new TerrainField(128).Raise(new(5f, 5f), 4f, 2f).Raise(new(60f, 60f), 4f, 2f);
        Assert.Equal(2f, field.WithSize(256)[60, 60]);
        Assert.Equal(2f, field.WithSize(64)[5, 5]);
        Assert.Equal(0f, field.WithSize(64).WithSize(128)[60, 60]);
    }

    [Theory]
    [InlineData("format = \"icicle.terrain@1\"\nseed = 1\nsamples = []\n", "icicle.terrain@2")]
    [InlineData("format = \"icicle.terrain@2\"\nsize = 100\n", "size")]
    [InlineData("format = \"icicle.terrain@2\"\nsize = 64\n[blocks.\"1,0\"]\nheights = 0.0\n", "\"1,0\"")]
    [InlineData("format = \"icicle.terrain@2\"\nsize = 64\n[blocks.\"0,0\"]\nheights = \"AA==\"\n", "\"0,0\"")]
    [InlineData("format = \"icicle.terrain@2\"\nsize = 64\n[blocks.\"0,0\"]\nheights = \"no\"\n", "\"0,0\"")]
    [InlineData("format = \"icicle.terrain@2\"\nsize = 64\n[blocks.\"0,0\"]\nheights = 1e9\n", "\"0,0\"")]
    public void AFileThatIsNoTerrainIsRefusedWithTheReason(string text, string says)
    {
        var problem = Assert.ThrowsAny<FormatException>(() => TerrainField.Parse(TomlCodec.Parse(text)));
        Assert.Contains(says, problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllHeightsAreThoseOfEachPlace()
    {
        var field = new TerrainField(128).Raise(new(-60f, 63f), 20f, 7f).Raise(new(3f, -5f), 9f, -2f);
        var heights = field.ToHeights();
        Assert.Equal(129 * 129, heights.Length);
        for (var i = 0; i < heights.Length; i++) Assert.Equal(field[i % 129 - 64, i / 129 - 64], heights[i]);
    }
}
