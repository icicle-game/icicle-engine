using System.Numerics;

namespace Icicle.Core.Tests;

/// <summary>A field read and written through its typed column holds what the World says it holds, whatever its default is.</summary>
public sealed class ColumnFieldTests
{
    // The first field moves every other one off word 0. Each type has a field with a default and one without.
    private static readonly ComponentSchema Schema = ComponentSchema.Create(
        ("first", FieldSchema.U32),
        ("f32", FieldSchema.F32), ("f32Default", FieldSchema.F32.Default(1.5f)),
        ("i32", FieldSchema.I32), ("i32Default", FieldSchema.I32.Default(-1)),
        ("u32", FieldSchema.U32), ("u32Default", FieldSchema.U32.Default(0xFFFF_FFFFu)),
        ("bool", FieldSchema.Bool), ("boolDefault", FieldSchema.Bool.Default(true)),
        ("mode", FieldSchema.EnumOf("a", "b", "c")), ("modeDefault", FieldSchema.EnumOf("a", "b", "c").Default("c")),
        ("entity", FieldSchema.EntityRef), ("entityDefault", FieldSchema.EntityRef.Default(new Entity(7))),
        ("vec2", FieldSchema.Vec2f), ("vec2Default", FieldSchema.Vec2f.Default(new[] { 1f, 2f })),
        ("vec3", FieldSchema.Vec3f), ("vec3Default", FieldSchema.Vec3f.Default(new[] { 1f, 2f, 3f })),
        ("vec4", FieldSchema.Vec4f), ("vec4Default", FieldSchema.Vec4f.Default(new[] { 0f, 0f, 0f, 1f })),
        ("items", FieldSchema.Array(FieldSchema.F32, 3)), ("itemsDefault", FieldSchema.Array(FieldSchema.F32, 3).Default(new[] { 1f, 2f, 3f })));

    private static readonly ComponentDefinition Everything = ComponentDefinition.Define("game.Everything", Schema);
    private static readonly ResourceDefinition Shared = ResourceDefinition.Define("game.Shared", Schema);

    [Fact]
    public void AFloatField() => Check("f32", 0f, 2.5f, static v => v, "f32Default", 1.5f);

    [Fact]
    public void AnI32Field() => Check("i32", 0, -40, static v => v, "i32Default", -1);

    [Fact]
    public void AU32Field() => Check("u32", 0u, 40u, static v => v, "u32Default", 0xFFFF_FFFFu);

    [Fact]
    public void ABoolField() => Check("bool", false, true, static v => v, "boolDefault", true);

    [Fact]
    public void AnEnumFieldIsTheIndexOfItsName() => Check("mode", 0u, 1u, static v => new[] { "a", "b", "c" }[v], "modeDefault", 2u);

    [Fact]
    public void AnEntityField() => Check("entity", Entity.None, new Entity(5UL << 32 | 9), static v => v, "entityDefault", new Entity(7));

    [Fact]
    public void AVec2Field() => Check("vec2", Vector2.Zero, new Vector2(3, 4), static v => new[] { v.X, v.Y }, "vec2Default", new Vector2(1, 2));

    [Fact]
    public void AVec3Field() => Check("vec3", Vector3.Zero, new Vector3(3, 4, 5), static v => new[] { v.X, v.Y, v.Z }, "vec3Default", new Vector3(1, 2, 3));

    [Fact]
    public void AVec4Field() => Check("vec4", Vector4.Zero, new Vector4(3, 4, 5, 6), static v => new[] { v.X, v.Y, v.Z, v.W }, "vec4Default", new Vector4(0, 0, 0, 1));

    [Fact]
    public void AnArrayOfUpToFourFloatsIsAVector() => Check("items", Vector3.Zero, new Vector3(3, 4, 5), static v => new object[] { v.X, v.Y, v.Z }, "itemsDefault", new Vector3(1, 2, 3));

    [Fact]
    public void EveryNaNIsStoredAsOne()
    {
        var words = new uint[Schema.StrideWords];
        var payload = BitConverter.UInt32BitsToSingle(0xFFC0_1234);

        Schema.Column<float>("f32").Write(words, 0, payload);
        Schema.Column<Vector3>("vec3").Write(words, 0, new Vector3(1, payload, 1));

        Assert.Equal(FieldSchema.FloatToCanonicalBits(float.NaN), words[Schema.GetField("f32").WordOffset]);
        Assert.Equal(FieldSchema.FloatToCanonicalBits(float.NaN), words[Schema.GetField("vec3").WordOffset + 1]);
    }

    [Fact]
    public void AColumnOfAnotherTypeThanItsFieldThrows()
    {
        Assert.Contains("\"u32\"", Assert.Throws<ArgumentException>(() => Schema.Column<float>("u32")).Message);
        Assert.Throws<ArgumentException>(() => Schema.Column<Vector4>("vec3"));
        Assert.Throws<ArgumentException>(() => Schema.Column<Entity>("vec2"));
        Assert.Throws<ArgumentException>(() => Schema.Column<Vector4>("items"));
    }

    [Fact]
    public void OnlyAFieldWithoutADefaultIsReadAsItIsStored()
    {
        Assert.Equal(Schema.GetField("items").WordOffset, Schema.UnmaskedOffset("items"));
        Assert.Contains("\"itemsDefault\"", Assert.Throws<InvalidOperationException>(() => Schema.UnmaskedOffset("itemsDefault")).Message);
    }

    private static World NewWorld() =>
        new(App.Assemble([new PluginDefinition("game.columns", register: [Everything, Shared])]).Registry);

    private static (ColumnView Column, int Row) RowOf(World world, Entity e)
    {
        var (archetype, chunk, row) = world.LocateOrThrow(e);
        Assert.True(archetype.TryGetSlot(Everything, out var slot));
        return (chunk.GetColumn(slot), row);
    }

    private static void Check<T>(string name, T empty, T given, Func<T, object> stored, string withDefault, T fallback) where T : unmanaged
    {
        using var world = NewWorld();
        world.Spawn(Everything.Init());
        var e = world.Spawn(Everything.Init());
        var (column, row) = RowOf(world, e);
        Assert.Equal(1, row);

        foreach (var (at, initial) in new[] { (name, empty), (withDefault, fallback) })
        {
            var field = Schema.Column<T>(at);
            Assert.Equal(initial, column.Get(field, row));

            column.Set(field, row, given);
            Assert.Equal(given, column.Get(field, row));
            Assert.Equal(stored(given), world.Get(e, Everything)![at]);

            world.InsertResource(Shared, (at, stored(given)));
            Assert.Equal(given, field.Read(world.GetResourceWords(Shared), 0));
            world.InsertResource(Shared);
            Assert.Equal(initial, field.Read(world.GetResourceWords(Shared), 0));
        }

        var others = world.Get(e, Everything)!.Where(f => f.Key != name && f.Key != withDefault);
        Assert.All(others, f => Assert.Equal(world.Get(world.Roots()[0], Everything)![f.Key], f.Value));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var column1 = Schema.Column<T>(withDefault);
        for (var i = 0; i < 100; i++) column1.Write(column.Words, 0, column1.Read(column.Words, 0));
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }
}
