using System.Numerics;
using Icicle.Core;

namespace Icicle.Core.Tests;

[IcicleComponent("glide.Walker")]
public partial struct Walker
{
    public Vector3 Speed;
    public float Turn;
}

/// <summary>A Camera that shows an Entity from above, as a shot does.</summary>
[IcicleComponent("glide.Films")]
public partial struct Films
{
    public Entity Whom;
    /// <summary>Where it cuts to another shot of it; 0 for nowhere.</summary>
    public float CutsAt;
}

/// <summary>A game that goes back, and finds what another player moves elsewhere than the last picture showed it.</summary>
public sealed partial class GlideTests
{
    private const float Dt = 1f / 60;

    private static readonly SystemDefinition Walk = SystemDefinition.Define("glide.walk", on: CoreSchedules.Update,
        run: static (Query<Walker, Mut<Transform>> walkers) =>
        {
            foreach (var (walker, at) in walkers)
                at.Value = at.Value with { Translation = at.Value.Translation + walker.Speed, Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, walker.Turn) };
        });

    /// <summary>How often the game has seen that something moved.</summary>
    [IcicleResource("glide.Seen")]
    public partial struct Seen
    {
        public uint Moves;
    }

    private static readonly SystemDefinition Watch = SystemDefinition.Define("glide.watch", on: CoreSchedules.Update,
        run: static (Query<Changed<GlobalTransform>> changed, ResMut<Seen> seen) =>
        {
            foreach (var _ in changed) seen.Value = new Seen { Moves = seen.Value.Moves + 1 };
        });

    private static readonly SystemDefinition Film = SystemDefinition.Define("glide.film", on: CoreSchedules.PostUpdate, @in: [TransformPlugin.ViewSetId],
        run: static (Query<Films, Mut<CameraShown>> cameras, Query<GlobalTransform> places) =>
        {
            foreach (var (films, shown) in cameras)
            {
                if (!places.TryGet(films.Whom, out var at)) continue;
                shown.Value = new CameraShown { Place = at.Translation + Vector3.UnitY, Turn = Quaternion.Identity, Cut = films.CutsAt > 0f && at.Translation.X > films.CutsAt ? 1u : 0u };
            }
        });

    private sealed class Game : IAsyncDisposable
    {
        public required App App { get; init; }
        public required Retakes Retakes { get; init; }
        public required Entity Watched { get; init; }

        /// <summary>Where the watched Entity was in the last picture.</summary>
        public GlobalTransform Drawn { get; private set; }

        /// <summary>Where the last picture was seen from, when a Camera films.</summary>
        public Vector3 DrawnFrom { get; private set; }

        /// <summary>How often the picture was told that something is elsewhere.</summary>
        public int Told { get; private set; }

        public GlobalTransform There => App.World.TryGet(Watched, out GlobalTransform at) ? at : default;

        public static async Task<Game> StartAsync(Func<World, (Entity Moves, Entity Watched)> spawn)
        {
            Game? game = null;
            var draw = SystemDefinition.Define("glide.draw", on: CoreSchedules.Extract, run: (Query<GlobalTransform, Changed<GlobalTransform>> changed, Query<CameraShown> cameras) =>
            {
                foreach (var (_, shown) in cameras) game!.DrawnFrom = shown.Place;
                // As what draws does, it looks only at what has changed.
                if (!changed.TryGet(game!.Watched, out var at, out _)) return;
                game.Drawn = at;
                game.Told++;
            });
            var app = App.Create(new AppOptions([new PluginDefinition("glide", register: [Walker.Definition, Films.Definition, Seen.Definition, Walk, Watch, Film, draw], requires: [TransformPlugin.Instance])]));
            await app.StartAsync();
            var (moves, watched) = spawn(app.World);
            game = new() { App = app, Retakes = app.GoOver(8), Watched = watched, Moves = moves };
            game.Step(default);
            return game;
        }

        public required Entity Moves { get; init; }

        public void Step(Walker walker, Take take = Take.Final, float dt = Dt)
        {
            App.World.Set(Moves, walker);
            Assert.True(Retakes.Step(dt, draw: true, take));
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static Task<Game> OneAsync() => Game.StartAsync(static world =>
    {
        var one = world.Spawn(new Walker(), new Transform(new Vector3(2, 0, 0)));
        return (one, one);
    });

    /// <summary>Guesses that nobody moves for five Steps, goes back and makes them again with what really happened.</summary>
    private static void Correct(Game game, Walker really)
    {
        var before = game.Retakes.Capture(null);
        for (var i = 0; i < 5; i++) game.Step(default, Take.Guess);
        game.Retakes.GoBack(before);
        for (var i = 0; i < 5; i++) game.Step(really, Take.Again);
        game.Retakes.Drop(before, null);
    }

    [Fact]
    public async Task WhatIsElsewhereGlidesThereInTheNextPictures()
    {
        await using var game = await OneAsync();
        var walks = new Walker { Speed = new(0.1f, 0, 0) };
        Correct(game, walks);
        // It is there at once, and only the picture is behind.
        Assert.Equal(2.5f, game.There.Translation.X, 4);
        var drawn = game.Drawn.Translation.X;
        Assert.Equal(2f, drawn);
        for (var i = 1; i <= 30; i++)
        {
            game.Step(walks);
            Assert.Equal(2.5f + i * 0.1f, game.There.Translation.X, 3);
            // It goes the way it walks, faster than it does, and in no picture by a leap.
            Assert.InRange(game.Drawn.Translation.X - drawn, 0.0999f, 0.25f);
            drawn = game.Drawn.Translation.X;
        }
        Assert.Equal(game.There, game.Drawn);
    }

    /// <summary>However many pictures the screen shows in a second.</summary>
    [Theory]
    [InlineData(3, 1f / 60)]
    [InlineData(6, 1f / 120)]
    public async Task HalfOfTheWayIsLeftAfterATwentiethOfASecond(int pictures, float dt)
    {
        await using var game = await OneAsync();
        Correct(game, new Walker { Speed = new(0.1f, 0, 0) });
        for (var i = 0; i < pictures; i++) game.Step(default, dt: dt);
        Assert.Equal(2.5f, game.There.Translation.X, 3);
        Assert.Equal(2.25f, game.Drawn.Translation.X, 3);
    }

    [Fact]
    public async Task ASecondCorrectionGoesOnFromWhereThePictureIs()
    {
        await using var game = await OneAsync();
        var walks = new Walker { Speed = new(0.1f, 0, 0) };
        Correct(game, walks);
        var before = game.Retakes.Capture(null);
        game.Step(default, Take.Guess);
        var drawn = game.Drawn.Translation.X;
        Assert.InRange(drawn, 2.05f, 2.2f);
        game.Retakes.GoBack(before);
        game.Step(walks, Take.Again);
        game.Step(walks);
        Assert.InRange(game.Drawn.Translation.X - drawn, 0.0999f, 0.25f);
    }

    [Fact]
    public async Task ThePictureIsToldUntilAllIsWhereItIs()
    {
        await using var game = await OneAsync();
        Correct(game, new Walker { Speed = new(0.1f, 0, 0) });
        // It stands still from now on.
        game.App.World.Remove<Walker>(game.Moves);
        for (var i = 0; i < 60; i++) Assert.True(game.Retakes.Step(Dt, draw: true, Take.Final));
        Assert.Equal(game.There, game.Drawn);
        var told = game.Told;
        Assert.InRange(told, 5, 40);
        for (var i = 0; i < 10; i++) Assert.True(game.Retakes.Step(Dt, draw: true, Take.Final));
        Assert.Equal(told, game.Told);
    }

    [Fact]
    public async Task WhatWasGuessedRightlyIsDrawnWhereItIs()
    {
        await using var game = await OneAsync();
        var walks = new Walker { Speed = new(0.1f, 0, 0) };
        var before = game.Retakes.Capture(null);
        for (var i = 0; i < 5; i++) game.Step(walks, Take.Guess);
        game.Retakes.GoBack(before);
        for (var i = 0; i < 5; i++) game.Step(walks, Take.Again);
        game.Step(walks);
        Assert.Equal(game.There, game.Drawn);
    }

    [Fact]
    public async Task WhatIsFarAwayIsThereAtOnce()
    {
        await using var game = await OneAsync();
        Correct(game, new Walker { Speed = new(5, 0, 0) });
        game.Step(default);
        Assert.Equal(27f, game.Drawn.Translation.X, 3);
    }

    [Fact]
    public async Task ALimbTurnsAroundTheBodyThatGlides()
    {
        // The hand is 1 m from the shoulder, which turns, on a body that stands.
        await using var game = await Game.StartAsync(static world =>
        {
            var body = world.Spawn(new Transform(new Vector3(0, 1, 0)));
            var shoulder = world.Spawn(new Walker(), new Transform(), new ChildOf(body));
            return (shoulder, world.Spawn(new Transform(new Vector3(1, 0, 0)), new ChildOf(shoulder)));
        });
        var turned = new Walker { Turn = 3 };
        Correct(game, turned);
        var steps = 0;
        for (var last = game.Drawn.Translation; steps < 40; steps++)
        {
            game.Step(turned);
            var hand = game.Drawn.Translation;
            Assert.Equal(1f, hand.Y, 4);
            // The arm is as long as ever.
            Assert.Equal(1f, new Vector2(hand.X, hand.Z).Length(), 3);
            Assert.InRange(Vector3.Distance(last, hand), 0f, 0.8f);
            last = hand;
        }
        Assert.Equal(game.There, game.Drawn);
        Assert.Equal(MathF.Cos(3), game.Drawn.Translation.X, 4);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(2.25f)]
    public async Task ACameraGlidesAlongWithWhomItShows_ButNotOverACut(float cutsAt)
    {
        await using var game = await Game.StartAsync(world =>
        {
            var one = world.Spawn(new Walker(), new Transform(new Vector3(2, 0, 0)));
            world.Spawn(new Transform(), new CameraShown(), new Films { Whom = one, CutsAt = cutsAt });
            return (one, one);
        });
        var walks = new Walker { Speed = new(0.1f, 0, 0) };
        Correct(game, walks);
        for (var i = 0; i < 30; i++)
        {
            game.Step(walks);
            if (i < 3) Assert.NotEqual(game.There, game.Drawn);
            Assert.Equal(0f, Vector3.Distance((cutsAt == 0f ? game.Drawn : game.There).Translation + Vector3.UnitY, game.DrawnFrom), 4);
            foreach (var (_, shown) in Query<CameraShown>.In(game.App.World)) Assert.Equal(game.There.Translation + Vector3.UnitY, shown.Place);
        }
    }

    [Fact]
    public async Task ThePictureLeavesNothingInTheWorld()
    {
        await using var game = await OneAsync();
        await using var plain = await OneAsync();
        var walks = new Walker { Speed = new(0.1f, 0, 0) };
        Correct(game, walks);
        for (var i = 0; i < 5; i++) plain.Step(walks);
        for (var i = 0; i < 5; i++)
        {
            game.Step(walks);
            plain.Step(walks);
            Assert.NotEqual(game.There, game.Drawn);
            Assert.Equal(plain.There, game.There);
            Assert.Equal(WorldHasher.Compute(plain.App.World).Hash, WorldHasher.Compute(game.App.World).Hash);
        }

        // Nor is it a change for the game, where nothing moves any more.
        foreach (var one in new[] { game, plain })
        {
            one.App.World.Remove<Walker>(one.Moves);
            for (var i = 0; i < 5; i++) Assert.True(one.Retakes.Step(Dt, draw: true, Take.Final));
        }
        Assert.NotEqual(game.There, game.Drawn);
        Assert.Equal(plain.App.World.GetResource(Seen.Definition), game.App.World.GetResource(Seen.Definition));
        Assert.Equal(WorldHasher.Compute(plain.App.World).Hash, WorldHasher.Compute(game.App.World).Hash);
    }
}
