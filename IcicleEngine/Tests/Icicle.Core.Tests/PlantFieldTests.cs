using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class PlantFieldTests
{
    private static readonly PlantKind Grass = new() { Name = "Grass" };
    private static readonly PlantKind Oak = new()
    {
        Name = "Oak \"old\"", Shape = PlantShape.Mesh, Mesh = "icicle.mesh:oakoakoak1", Material = "icicle.material:barkbark11", PerSquareMeter = 0.05f, MinSize = 0.7f, MaxSize = 1.6f,
        MaxSlope = 0.4f, MinHeight = -2f, MaxHeight = 80f, Align = 0f, Range = 200f, CastsShadow = true, Trunk = new(0.3f, 4f),
    };

    private static PlantField Meadow(int size = 128) =>
        new PlantField(size, [Grass, Oak]).Paint(0, new(-10f, 4f), 20f, 1f).Paint(1, new(30f, 30f), 9f, 0.6f).Paint(0, new(-12f, 4f), 5f, -0.5f);

    private static string Text(PlantField field) => System.Text.Encoding.UTF8.GetString(PlantField.Kind.Author!(field.ToJson(), null!));

    private static PlantField Reread(PlantField field) => PlantField.Parse(TomlCodec.Parse(Text(field)));

    [Fact]
    public void TheBrushAddsPlantsUpToAllAndTakesThemAway()
    {
        var field = new PlantField(64, [Grass, Oak]);
        var once = field.Paint(0, Vector2.Zero, 10f, 0.4f);
        Assert.Equal(0f, field.Density(0, 0, 0));
        Assert.Equal(0.4f, once.Density(0, 0, 0), 0.005f);
        Assert.InRange(once.Density(0, 5, 0), 0.1f, 0.3f);
        Assert.Equal(0f, once.Density(0, 10, 0));
        Assert.Equal(0f, once.Density(1, 0, 0));
        var full = once.Paint(0, Vector2.Zero, 10f, 0.4f).Paint(0, Vector2.Zero, 10f, 0.4f);
        Assert.Equal(1f, full.Density(0, 0, 0));
        Assert.Equal(0f, full.Paint(0, Vector2.Zero, 10f, -1f).Density(0, 0, 0));
        // Nothing grows past the edge.
        Assert.Equal(0f, full.Paint(0, new(-32f, 0f), 10f, 1f).Density(0, -33, 0));
        Assert.Same(full, full.Paint(0, Vector2.Zero, 5f, 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => full.Paint(2, Vector2.Zero, 5f, 1f));
    }

    /// <summary>A step of the brush in one frame is less than one of the 255 that a file knows.</summary>
    [Fact]
    public void ManySmallStepsPaintAsMuchAsOneLargeOne()
    {
        var field = new PlantField(64, [Grass]);
        for (var i = 0; i < 600; i++) field = field.Paint(0, Vector2.Zero, 8f, 0.001f);
        Assert.InRange(field.Density(0, 0, 0), 0.5f, 0.7f);
    }

    [Fact]
    public void AFileHoldsItsKindsAndEveryBlockEvenAnEmptyOne()
    {
        var field = Meadow();
        var restored = Reread(field);
        Assert.Equal([Grass, Oak], restored.Kinds);
        for (var kind = 0; kind < 2; kind++)
        for (var z = -64; z < 64; z++)
        for (var x = -64; x < 64; x++) Assert.Equal(field.Density(kind, x, z), restored.Density(kind, x, z));
        var text = Text(field);
        Assert.Equal(text, Text(restored));
        Assert.Equal(16, text.Split("[blocks.").Length - 1);
        // What has its usual value is not in the file.
        Assert.Contains("[[kinds]]\nname = \"Grass\"\n\n", text, StringComparison.Ordinal);
        Assert.Equal(["icicle.mesh:oakoakoak1", "icicle.material:barkbark11"], PlantField.Kind.Dependencies!(field));
    }

    [Fact]
    public void KindsComeGoAndChangeTheirNameWithTheirPaint()
    {
        var field = Meadow();
        var next = field.WithKinds([(Oak, 1), (new() { Name = "Moss" }, -1), (Grass with { Name = "Tall grass" }, 0)]);
        Assert.Equal(["Oak \"old\"", "Moss", "Tall grass"], next.Kinds.Select(static kind => kind.Name));
        Assert.Equal(field.Density(1, 30, 30), next.Density(0, 30, 30));
        Assert.Equal(0f, next.Density(1, -10, 4));
        Assert.Equal(field.Density(0, -10, 4), next.Density(2, -10, 4));
        Assert.Throws<ArgumentException>(() => field.WithKinds([(Oak, 1), (Oak, 1)]));
    }

    [Fact]
    public void APatchCarriesTheBlocksThatChangedAndTheKindsIfTheyDid()
    {
        var before = Meadow();
        var after = before.Paint(0, new(-40f, -40f), 6f, 1f);
        var patch = after.ChangesFrom(before);
        Assert.False(patch.ContainsKey("kinds"));
        Assert.Equal(["-2,-2"], ((JsonObject)patch["blocks"]!).Select(static block => block.Key));
        Assert.Equal(TomlCodec.Emit(after.ToJson()), TomlCodec.Emit(before.Patched(patch).ToJson()));
        var fewer = after.WithKinds([(Oak, 1)]);
        Assert.Equal(TomlCodec.Emit(fewer.ToJson()), TomlCodec.Emit(after.Patched(fewer.ChangesFrom(after)).ToJson()));
        Assert.True(after.SameIn(before, 0, 0, 0, 64, 64));
        Assert.False(after.SameIn(before, 0, -64, -64, 64, 64));
        Assert.True(after.SameIn(before, 1, -64, -64, 64, 64));
        // A patch of nothing takes paint away.
        var bare = after.Paint(0, new(-40f, -40f), 20f, -1f).Paint(0, new(-40f, -40f), 20f, -1f).Paint(0, new(-40f, -40f), 20f, -1f);
        Assert.Equal(0f, after.Patched(bare.ChangesFrom(after)).Density(0, -40, -40));
    }

    [Theory]
    [InlineData("format = \"icicle.plants@0\"\n", "icicle.plants@1")]
    [InlineData("format = \"icicle.plants@1\"\nsize = 64\n[[kinds]]\nname = \"A\"\n[[kinds]]\nname = \"A\"\n", "\"A\"")]
    [InlineData("format = \"icicle.plants@1\"\nsize = 64\n[[kinds]]\nname = \"A\"\nshape = \"rock\"\n", "kinds[0].shape")]
    [InlineData("format = \"icicle.plants@1\"\nsize = 64\n[[kinds]]\nname = \"A\"\nperSquareMeter = 0\n", "kinds[0].perSquareMeter")]
    [InlineData("format = \"icicle.plants@1\"\nsize = 64\n[[kinds]]\nname = \"A\"\ncolour = 1\n", "kinds[0].colour")]
    [InlineData("format = \"icicle.plants@1\"\nsize = 64\n[[kinds]]\nname = \"A\"\n[blocks.\"0,0\"]\nB = 3\n", "\"B\"")]
    [InlineData("format = \"icicle.plants@1\"\nsize = 64\n[[kinds]]\nname = \"A\"\n[blocks.\"0,0\"]\nA = 256\n", "\"0,0\"")]
    public void AFileThatIsNoneIsRefusedWithTheReason(string text, string says)
    {
        var problem = Assert.ThrowsAny<FormatException>(() => PlantField.Parse(TomlCodec.Parse(text)));
        Assert.Contains(says, problem.Message, StringComparison.Ordinal);
    }
}
