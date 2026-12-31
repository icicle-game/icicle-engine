using System.Numerics;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class WorldImageTests
{
    private static readonly ObjectComponentDefinition<string> Label = ComponentDefinition.DefineObject<string>("typed.Label");
    private static readonly ResourceDefinition<List<int>> Kept = ResourceDefinition.DefineObject<List<int>>("typed.Kept");
    private static readonly ResourceDefinition<List<int>> Service = ResourceDefinition.DefineObject<List<int>>("typed.Service", state: false);

    private static World Make(int chunkRows = 4)
    {
        var app = App.Assemble([TransformPlugin.Instance, new PluginDefinition("typed", register: [Speed.Definition, Place.Definition, Marked.Definition, Hat.Definition, Score.Definition, Label, Kept, Service])]);
        var world = new World(app.Registry, new WorldOptions(ChunkRows: chunkRows));
        world.InsertObjectResource(Kept, [1]);
        world.InsertObjectResource(Service, [1]);
        return world;
    }

    /// <summary>One made-up Step of a game that does everything a World allows, the same for the same number.</summary>
    private static void Play(World world, int step)
    {
        world.Tick += 7;
        var random = new Random(step);
        var alive = new List<Entity>();
        foreach (var root in world.Roots()) Collect(root);
        void Collect(Entity e)
        {
            alive.Add(e);
            foreach (var child in world.Children(e)) Collect(child);
        }
        Entity Any() => alive[random.Next(alive.Count)];

        for (var n = 0; n < 3; n++)
        {
            var parent = alive.Count > 0 && random.Next(2) == 0 ? new[] { ChildOf.Definition.Init(new ChildOf(Any())) } : [];
            alive.Add(world.Spawn([.. parent, Speed.Definition.Init(new Speed(step)), CoreComponents.SceneId.Init($"thing{step % 5}/{n}"), Label.Init($"made in {step}")]));
        }
        world.Tick++;
        world.Set(Any(), Place.Definition, new Place { At = new Vector2(step, 1) });
        world.Insert(Any(), Marked.Definition);
        if (step % 3 == 0) world.Despawn(Any());
        alive.RemoveAll(e => !world.Alive(e));
        world.Remove(Any(), Marked.Definition);
        world.Remove(Any(), Label);
        world.Insert(Any(), CoreComponents.SceneId, $"renamed{step}");
        var moved = Any();
        if (world.Has(moved, CoreComponents.ChildOf)) world.Remove(moved, CoreComponents.ChildOf);
        if (world.Roots() is { Count: > 1 } roots) world.Reorder(roots[^1], roots[0]);
        world.SetResource(Score.Definition, new Score { Points = step, Won = step % 2 == 0 });
        world.InsertObjectResource(Kept, [step]);
        world.InsertObjectResource(Service, [step]);
    }

    /// <summary>All a World answers about itself, in the order it answers it.</summary>
    private static string Told(World world)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine($"tick {world.Tick}, {world.AliveEntityCount} alive, points {world.GetResource(Score.Definition).Points}, kept {string.Join(',', world.GetObjectResource(Kept)!)}");
        foreach (var archetype in world.Archetypes)
        {
            foreach (var chunk in archetype.Chunks)
            {
                text.AppendLine($"{string.Join('+', archetype.Components.Select(static c => c.Id))} changed {string.Join(',', chunk.Ticks.ToArray())}");
                foreach (var e in chunk.Entities)
                {
                    text.Append($"  {e} under {(world.Has(e, CoreComponents.ChildOf) ? world.Get<ChildOf>(e).Parent : null)} before {world.NextSibling(e)} first {world.FirstChild(e)}");
                    text.Append($" id {world.GetObject<string>(e, CoreComponents.SceneId)} label {world.GetObject<string>(e, Label)}");
                    if (world.TryGet<Speed>(e, out var speed)) text.Append($" speed {speed.Value} {speed.Name}");
                    if (world.TryGet<Place>(e, out var place)) text.Append($" at {place.At}");
                    text.AppendLine();
                }
            }
        }
        text.AppendLine($"roots {string.Join(' ', world.Roots())}");
        foreach (var id in world.SceneIdKeys.Order(StringComparer.Ordinal)) text.AppendLine($"{id} is {world.FindBySceneId(id)}");
        return text.ToString();
    }

    [Fact]
    public void AShownImageIsTheWorldAsItWasAndTheWorldGoesOnAsIfNobodyHadLooked()
    {
        using var watched = Make();
        using var left = Make();
        var told = new List<string>();
        var images = new List<WorldImage>();
        for (var step = 0; step < 40; step++)
        {
            Play(watched, step);
            Play(left, step);
            told.Add(Told(watched));
            images.Add(watched.Capture(images.LastOrDefault()));
        }

        foreach (var past in new[] { 3, 39, 0, 17 })
        {
            watched.Show(images[past]);
            Assert.Same(images[past], watched.Shown);
            Assert.Equal(told[past], Told(watched));
        }
        watched.Return();
        Assert.Null(watched.Shown);
        Assert.Equal(told[39], Told(watched));

        for (var step = 40; step < 80; step++)
        {
            Play(watched, step);
            Play(left, step);
            Assert.Equal(Told(left), Told(watched));
        }
        Assert.Equal(WorldHasher.Compute(left).Hash, WorldHasher.Compute(watched).Hash);
    }

    [Fact]
    public void AnImageTakesOnlyTheColumnsThatDiffer()
    {
        using var world = Make(chunkRows: 256);
        var hats = Enumerable.Range(0, 1000).Select(i => world.Spawn(Hat.Definition, new Hat { Height = i })).ToArray();
        var first = world.Capture();
        Assert.Equal(first.Bytes, first.OwnBytes);

        var same = world.Capture(first);
        Assert.Equal((first.Bytes, 0L), (same.Bytes, same.OwnBytes));

        // 256 rows of one float: the only column of the Chunk that holds it.
        world.Set(hats[300], Hat.Definition, new Hat { Height = -1f });
        Assert.Equal(256 * 4, world.Capture(same).OwnBytes);
    }

    [Fact]
    public void AWriteThatMarksNoChangeIsInTheNextImage()
    {
        using var world = Make();
        var hat = world.Spawn(Hat.Definition, new Hat { Height = 1f });
        var before = world.Capture();
        world.GetRawWords(hat, Hat.Definition)[0] = BitConverter.SingleToUInt32Bits(2f);
        var after = world.Capture(before);

        world.Show(before);
        Assert.Equal(1f, world.Get<Hat>(hat).Height);
        world.Show(after);
        Assert.Equal(2f, world.Get<Hat>(hat).Height);
    }

    [Fact]
    public void AnImageOfAWorldThatWentBackKnowsOnlyTheSceneIdsOfThen()
    {
        using var world = Make();
        var before = world.Capture();
        world.Spawn(CoreComponents.SceneId.Init("late"));
        var after = world.Capture(before);
        world.GoBack(before);
        var again = world.Capture(after);

        world.GoBack(after);
        Assert.NotNull(world.FindBySceneId("late"));
        world.GoBack(again);
        Assert.Null(world.FindBySceneId("late"));
    }

    [Fact]
    public void LookingBackTellsNoLifecycleMessageButThatAllWasReplaced()
    {
        using var world = Make();
        var before = world.Capture();
        world.Spawn(Speed.Definition, new Speed(1f));
        var added = world.Messages.Live(LifecycleMessage.Added(Speed.Definition));
        var observed = new List<StructuralChangeKind>();
        world.Observe = (kind, entity, components) => observed.Add(kind);

        world.Show(before);
        Assert.Equal(1, world.Replacements);
        world.Return();
        Assert.Equal(2, world.Replacements);
        world.Return();
        Assert.Equal(2, world.Replacements);

        Assert.Equal(added, world.Messages.Live(LifecycleMessage.Added(Speed.Definition)));
        Assert.Equal((0L, 0L), world.Messages.Live(LifecycleMessage.Removed(Speed.Definition)));
        Assert.Equal([StructuralChangeKind.Replace, StructuralChangeKind.Replace], observed);
    }

    [Fact]
    public void AnImageShowsOnlyInItsOwnWorld()
    {
        using var one = Make();
        using var other = Make();
        Assert.Throws<ArgumentException>(() => other.Show(one.Capture()));
        Assert.Null(other.Shown);
    }
}
