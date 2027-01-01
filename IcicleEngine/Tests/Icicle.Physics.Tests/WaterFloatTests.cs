using System.Numerics;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Physics.Jolt;
using Icicle.Render;

namespace Icicle.Physics.Tests;

public sealed class WaterFloatTests
{
    private static async Task<App> StartAsync(params PluginRef[] more)
    {
        var app = App.Create(new AppOptions([RenderPlugins.Default, JoltPhysicsPlugin.Instance, WaterPlugin.Instance, .. more], ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        return app;
    }

    /// <summary>Water with its calm surface at <paramref name="top"/> and 20 m deep, unless it says otherwise.</summary>
    private static Entity Lake(App app, Water water, float top = 0f, float half = 50f, float depth = 20f, Vector2 at = default) =>
        app.World.Spawn(new Transform(new(at.X, top - depth / 2f, at.Y)), new Volume { HalfExtents = new(half, depth / 2f, half) }, water);

    private static Water Still => new() { WaveHeight = 0f };

    private static Entity Body(App app, Vector3 at, Collider collider, float mass = 0f) =>
        app.World.Spawn(new Transform(at), new RigidBody { Kind = RigidBodyKind.Dynamic, Mass = mass }, collider);

    private static Collider Box(Vector3 half, float density) => new() { Shape = ColliderShapeKind.Box, HalfExtents = half, Density = density };

    private static void Run(App app, float seconds)
    {
        for (var i = 0; i < seconds * 60f; i++) app.Step(1.0 / 60);
    }

    private static Vector3 Place(App app, Entity body) => app.World.Get<Transform>(body).Translation;

    // Archimedes: the share under water is the density over that of water, so 0.08 m of 0.8 m, 0.28 m of 0.7 m and half a ball.
    [Theory]
    [InlineData("crate", 0.32f)]
    [InlineData("raft", 0.07f)]
    [InlineData("ball", 0f)]
    [InlineData("capsule", 0f)]
    [InlineData("barrel", 0f)]
    [InlineData("hull", 0f)]
    public async Task ABodyFloatsAsHighAsItsDensityLetsIt(string kind, float height)
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        var at = new Vector3(3f, 0.5f, -2f);
        var body = kind switch
        {
            "crate" => Body(app, at, Box(new(0.4f), 100f)),
            "raft" => Body(app, at, Box(new(0.7f, 0.35f, 2.2f), 400f)),
            "ball" => Body(app, at, new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.5f, Density = 500f }),
            "capsule" => Body(app, at, new Collider { Shape = ColliderShapeKind.Capsule, Radius = 0.3f, HalfHeight = 0.6f, Density = 500f }),
            "barrel" => Body(app, at, new Collider { Shape = ColliderShapeKind.Cylinder, Radius = 0.3f, HalfHeight = 0.4f, Density = 500f }),
            // An octahedron, which fills a third of the box around its points.
            _ => app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { at.X, at.Y, at.Z })),
                PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                PhysicsComponents.Collider.Init(("shape", "convexHull"), ("density", 500f)),
                PhysicsComponents.ConvexHull.Init(new Vector3[] { new(1f, 0f, 0f), new(-1f, 0f, 0f), new(0f, 0.5f, 0f), new(0f, -0.5f, 0f), new(0f, 0f, 1f), new(0f, 0f, -1f) })),
        };
        Run(app, 20f);
        Assert.Equal(height, Place(app, body).Y, 0.01f);
        Assert.True(app.World.Get<Velocity>(body).Linear.Length() < 0.01f);
    }

    [Fact]
    public async Task WhatIsAsHeavyAsWaterStaysWhereItIsAndWhatIsHeavierSinks()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        var same = Body(app, new(0f, -5f, 0f), Box(new(0.5f), 1000f));
        var stone = Body(app, new(5f, -5f, 0f), Box(new(0.5f), 2000f));
        Run(app, 3f);
        Assert.Equal(-5f, Place(app, same).Y, 0.01f);
        Assert.InRange(Place(app, stone).Y, -19f, -10f);
    }

    // What a stone of granite and a slab of concrete reach in water is 1 to 2 m/s for a decimeter, and more for a meter.
    [Theory]
    [InlineData(0.1f, 1f, 2f)]
    [InlineData(1f, 2.5f, 5f)]
    public async Task ABigStoneSinksFasterThanASmallOne(float side, float slowest, float fastest)
    {
        await using var app = await StartAsync();
        Lake(app, Still, depth: 200f);
        var stone = Body(app, new(0f, -2f, 0f), Box(new(side / 2f), 2600f));
        Run(app, 5f);
        Assert.InRange(-app.World.Get<Velocity>(stone).Linear.Y, slowest, fastest);
    }

    [Fact]
    public async Task ABodyThatWeighsNextToNothingComesToRestOnTheWater()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        var balloon = Body(app, new(0f, 3f, 0f), new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.3f }, mass: 0.02f);
        var plate = Body(app, new(4f, -3f, 0f), Box(new(0.6f, 0.02f, 0.4f), 1f));
        var highest = 0f;
        for (var i = 0; i < 1200; i++)
        {
            app.Step(1.0 / 60);
            highest = MathF.Max(highest, MathF.Max(Place(app, balloon).Y, Place(app, plate).Y));
        }
        Assert.True(highest < 3.01f, $"thrown up to {highest}");
        Assert.Equal(0.3f, Place(app, balloon).Y, 0.01f);
        Assert.Equal(0.02f, Place(app, plate).Y, 0.01f);
        Assert.InRange(app.World.Get<Velocity>(balloon).Linear.Length(), 0f, 0.01f);
        Assert.InRange(app.World.Get<Velocity>(plate).Linear.Length(), 0f, 0.01f);
    }

    [Fact]
    public async Task ARaftGoesDownByTheWeightOfItsLoad()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        // 4 m³ at 300 kg/m³ and a crate of 600 kg: 1800 kg push 1.8 m³ aside, 0.45 m of the 1 m the raft is high.
        var raft = Body(app, new(0f, 0.2f, 0f), Box(new(1f, 0.5f, 1f), 300f));
        var crate = Body(app, new(0f, 1f, 0f), Box(new(0.25f), 0f), mass: 600f);
        Run(app, 15f);
        Assert.Equal(0.05f, Place(app, raft).Y, 0.02f);
        Assert.Equal(0.8f, Place(app, crate).Y, 0.03f);
    }

    // A long beam of a density s times that of water lies flat when width² > 6 s (1 - s) height²: at 0.4 from 1.2 times the height on.
    [Theory]
    [InlineData(1.1f, false)]
    [InlineData(1.3f, true)]
    public async Task ABeamTurnsOverWhenItIsTooNarrowForItsHeight(float width, bool liesFlat)
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        var beam = Body(app, default, Box(new(width / 2f, 0.5f, 4f), 400f));
        app.World.Set(beam, new Transform(default, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.05f)));
        Run(app, 40f);
        var up = Vector3.Transform(Vector3.UnitY, app.World.Get<Transform>(beam).Rotation).Y;
        Assert.True(liesFlat ? up > 0.999f : up < 0.95f, $"up is {up}");
    }

    // Weight and what the water pushes grow alike, so on the Moon a boat lies as deep as on Earth.
    [Fact]
    public async Task ABodyFloatsAsHighWhereAVolumeOfPhysicsHasAGravityOfItsOwn()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        app.World.Spawn(new Transform(), new Volume { HalfExtents = new(50f) }, new PhysicsVolume { Flags = PhysicsVolumeFlags.OverrideGravity, Gravity = new(0f, -1.62f, 0f) });
        var crate = Body(app, new(0f, 0.2f, 0f), Box(new(0.5f), 750f));
        Run(app, 40f);
        Assert.Equal(-0.25f, Place(app, crate).Y, 0.01f);
    }

    [Fact]
    public async Task ABodyFloatsAsHighWhenItIsScaledOrFallsSlowlyOrIsNotBuiltAroundItsMiddle()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        var big = Body(app, new(0f, 0.5f, 0f), Box(new(0.4f), 250f));
        app.World.Set(big, new Transform(new(0f, 0.5f, 0f)) with { Scale = new(2f) });
        var slow = app.World.Spawn(new Transform(new(5f, 0.5f, 0f)), new RigidBody { Kind = RigidBodyKind.Dynamic, GravityScale = 0.25f }, Box(new(0.4f), 250f));
        var corners = from x in new[] { 2f, 4f } from y in new[] { 1f, 2f } from z in new[] { -1f, 1f } select new Vector3(x, y, z);
        var aside = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "convexHull"), ("density", 250f)),
            PhysicsComponents.ConvexHull.Init(corners.ToArray()));
        Run(app, 30f);
        Assert.Equal(0.4f, Place(app, big).Y, 0.01f);
        Assert.Equal(0.2f, Place(app, slow).Y, 0.01f);
        // Its middle is 1.5 m above its place, and 0.25 m above the water.
        Assert.Equal(-1.25f, Place(app, aside).Y, 0.01f);
        Assert.True(Vector3.Transform(Vector3.UnitY, app.World.Get<Transform>(aside).Rotation).Y > 0.999f);
    }

    [Fact]
    public async Task ABallStaysOnTheHighestWaves()
    {
        await using var app = await StartAsync();
        Lake(app, new Water { WaveHeight = 1.5f, WaveLength = 25f });
        var ball = Body(app, new(0f, 0.2f, 0f), new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.15f, Density = 500f });
        var (high, off) = (0f, 0f);
        for (var i = 0; i < 1800; i++)
        {
            app.Step(1.0 / 60);
            if (i < 300) continue;
            var at = Place(app, ball);
            high = MathF.Max(high, at.Y);
            off = MathF.Max(off, MathF.Abs(at.Y - (Water.DepthAt(app.World, at with { Y = -3f }) - 3f)));
        }
        Assert.True(high > 0.5f, $"rides up to {high}");
        Assert.True(off < 0.25f, $"{off} m off the surface");
    }

    [Fact]
    public async Task WithoutItsVolumeThereIsNoWater()
    {
        await using var app = await StartAsync();
        var lake = Lake(app, Still);
        var crate = Body(app, new(0f, 0.5f, 0f), Box(new(0.4f), 100f));
        Run(app, 15f);
        Assert.Equal(0.32f, Place(app, crate).Y, 0.01f);
        var volume = app.World.Get<Volume>(lake);
        app.World.Set(lake, volume with { Flags = VolumeFlags.None });
        Run(app, 1f);
        Assert.InRange(app.World.Get<Velocity>(crate).Linear.Y, -10.5f, -9f);
        app.World.Set(lake, volume);
        Run(app, 20f);
        Assert.Equal(0.32f, Place(app, crate).Y, 0.01f);
    }

    // Its capsules push 91 liters aside and weigh 70 kg.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALimpFigureFloats(bool whereAVolumeOfPhysicsHasAGravityOfItsOwn)
    {
        await using var app = await StartAsync(RagdollPlugin.Plugin);
        Lake(app, Still);
        if (whereAVolumeOfPhysicsHasAGravityOfItsOwn)
            app.World.Spawn(new Transform(), new Volume { HalfExtents = new(50f) }, new PhysicsVolume { Flags = PhysicsVolumeFlags.OverrideGravity, Gravity = new(0f, -4f, 0f) });
        var person = RagdollFigure.Stand(app.World, new(0f, 1f, 0f));
        app.Step(1.0 / 60);
        person.GoLimp();
        Run(app, 30f);
        Assert.InRange(person.Shown("hips").Y, -0.4f, 0f);
        Assert.InRange(person.Shown("torso").Y, -0.4f, 0.1f);
        Assert.True(RagdollFigure.Parts.All(part => app.World.Get<Velocity>(person.Joints[part.Name]).Linear.Length() < 0.1f), "It does not come to rest.");
        Assert.True(person.Stretch < 0.01f && person.BeyondLimits < 3f);

        // One that gets up again is moved by its animation.
        person.Recover();
        Run(app, 1f);
        Assert.Equal(0f, app.World.Get<RagdollState>(person.Figure).Weight);
    }

    [Fact]
    public async Task ABoatRidesTheWaves()
    {
        await using var app = await StartAsync();
        Lake(app, new Water { WaveHeight = 1.5f, WaveLength = 25f });
        var boat = Body(app, new(0f, 0.2f, 0f), Box(new(0.7f, 0.35f, 2.2f), 400f));
        float low = 0f, high = 0f, off = 0f, tilt = 1f;
        for (var i = 0; i < 1800; i++)
        {
            app.Step(1.0 / 60);
            if (i < 300) continue;
            var at = app.World.Get<Transform>(boat);
            (low, high) = (MathF.Min(low, at.Translation.Y), MathF.Max(high, at.Translation.Y));
            off = MathF.Max(off, MathF.Abs(at.Translation.Y - 0.07f - (Water.DepthAt(app.World, at.Translation with { Y = -3f }) - 3f)));
            tilt = MathF.Min(tilt, Vector3.Transform(Vector3.UnitY, at.Rotation).Y);
        }
        Assert.True(high - low > 0.6f, $"rides from {low} to {high}");
        Assert.True(off < 0.5f, $"{off} m off the surface");
        Assert.InRange(tilt, 0.7f, 0.998f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhereWatersOverlapABodyFloatsOnTheHighest(bool highestFirst)
    {
        await using var app = await StartAsync();
        if (highestFirst) Lake(app, Still, top: 1.5f);
        Lake(app, Still);
        if (!highestFirst) Lake(app, Still, top: 1.5f);
        var crate = Body(app, new(0f, 2f, 0f), Box(new(0.4f), 500f));
        Run(app, 15f);
        Assert.Equal(1.5f, Place(app, crate).Y, 0.01f);
    }

    [Fact]
    public async Task ACurrentTakesABodyAlongAndLeavesTheOneOnLand()
    {
        await using var app = await StartAsync();
        Lake(app, new Water { WaveHeight = 0f, Flow = new(1.5f, -0.5f) }, half: 50f);
        app.World.Spawn(new Transform(new(60f, -0.5f, 0f)), new RigidBody(), Box(new(5f, 0.5f, 5f), 0f));
        var crate = Body(app, default, Box(new(0.4f), 500f));
        var ashore = Body(app, new(60f, 0.4f, 0f), Box(new(0.4f), 500f));
        Run(app, 10f);
        var moving = app.World.Get<Velocity>(crate).Linear;
        Assert.Equal(1.5f, moving.X, 0.1f);
        Assert.Equal(-0.5f, moving.Z, 0.05f);
        Assert.Equal(new Vector3(60f, 0.4f, 0f), Place(app, ashore), (a, b) => (a - b).Length() < 0.02f);
        Assert.True(app.World.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!.GetBody(ashore)!.Value.Sleeping);
    }

    [Fact]
    public async Task TheForceAGameSetsStaysItsOwnAndPushesAsWell()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        var crate = app.World.Spawn(new Transform(), new RigidBody { Kind = RigidBodyKind.Dynamic }, Box(new(0.5f, 0.25f, 1f), 500f), new ExternalForce { Force = new(850f, 0f, 0f) });
        Run(app, 10f);
        Assert.Equal(new Vector3(850f, 0f, 0f), app.World.Get<ExternalForce>(crate).Force);
        // 500 kg of water pushed aside by a body of 1 m³: at 1 m/s 1.2 + 1 / 2 per second, which is 850 N.
        Assert.Equal(1f, app.World.Get<Velocity>(crate).Linear.X, 0.05f);
        Assert.Equal(0f, Place(app, crate).Y, 0.02f);
    }

    [Fact]
    public async Task ABodyFloatsTheSameHoweverManyPicturesASecondHas()
    {
        async Task<Vector3> Drift(int picturesASecond)
        {
            await using var app = await StartAsync();
            Lake(app, new Water { WaveHeight = 1.5f, WaveLength = 25f, Flow = new(1f, 0f) });
            var crate = Body(app, new(0f, 0.5f, 0f), Box(new(0.4f), 300f));
            for (var i = 0; i < 5 * picturesASecond; i++) app.Step(1.0 / picturesASecond);
            return Place(app, crate);
        }
        var often = await Drift(60);
        var seldom = await Drift(20);
        Assert.True((often - seldom).Length() < 0.02f, $"{often} and {seldom}");
    }

    [Fact]
    public async Task TwoRunsEndAtOneWorldHash()
    {
        async Task<string> Hash()
        {
            await using var app = await StartAsync();
            Lake(app, new Water { WaveHeight = 1f });
            for (var i = 0; i < 60; i++) Body(app, new(i % 6 * 1.1f, 1f + i % 5, i / 6 * 0.9f), Box(new(0.4f, 0.3f, 0.5f), 100f + 20f * i));
            Run(app, 5f);
            return WorldHasher.Compute(app.World).Hash;
        }
        Assert.Equal(await Hash(), await Hash());
    }

    // As when a guess fails in a game for several players.
    [Fact]
    public async Task WhatPushedInAStepThatFailedDoesNotPushInTheNext()
    {
        async Task<string> Hash(bool fails)
        {
            var broken = false;
            await using var app = await StartAsync(new PluginDefinition("game", register: [SystemDefinition.Define(
                "game.breaks", on: CoreSchedules.FixedUpdate, @in: [PhysicsPlugin.PhysicsSetId], after: ["icicle.water.float"], before: [PhysicsStep.PrepareSystemId],
                run: (World world) => { if (broken) throw new InvalidOperationException("It broke."); })]));
            Lake(app, Still);
            Body(app, new(0f, 0.5f, 0f), Box(new(0.4f), 300f));
            Person(app, new(3f, 0.5f, 0f));
            Run(app, 1f);
            if (fails)
            {
                var before = app.Capture();
                broken = true;
                Assert.ThrowsAny<Exception>(() => app.Step(1.0 / 60));
                broken = false;
                app.GoBack(before);
            }
            Run(app, 1f);
            return WorldHasher.Compute(app.World).Hash;
        }
        Assert.Equal(await Hash(false), await Hash(true));
    }

    [Fact]
    public async Task WaterPushesOnceInEachStepAlsoInAGameWithoutPhysicsVolumes()
    {
        async Task<Vector3> Floats(params PluginRef[] game)
        {
            await using var app = await StartAsync(game);
            Lake(app, Still);
            var crate = Body(app, new(0f, 0.5f, 0f), Box(new(0.4f), 300f));
            Run(app, 3f);
            return Place(app, crate);
        }
        var without = new PluginDefinition("game", register: [RegistryOverrides.Disable(SystemDefinition.Kind, PhysicsVolumes.ApplySystemId)]);
        Assert.Equal(await Floats(), await Floats(without));
    }

    /// <summary>A person 1.8 m tall who walks as the Game says.</summary>
    private static Entity Person(App app, Vector3 at, Vector3 walks = default) =>
        app.World.Spawn(new Transform(at), new CharacterController(), new CharacterMove { Velocity = walks });

    [Fact]
    public async Task ACharacterFloatsWithItsHeadOutOfTheWaterAndSwimsAsFastAsItWalks()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        var person = Person(app, new(-20f, 1.5f, 0f), walks: new(2f, 0f, 0f));
        Run(app, 10f);
        var at = Place(app, person);
        Assert.InRange(at.Y + 0.9f, 0.25f, 0.45f);
        Assert.InRange(app.World.Get<CharacterState>(person).Velocity.Y, -0.02f, 0.02f);
        Assert.Equal(0f, at.X, 0.1f);
    }

    [Fact]
    public async Task ACharacterWithoutWeightStaysAtItsDepth()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        var diver = app.World.Spawn(new Transform(new(0f, -5f, 0f)), new CharacterController { GravityScale = 0f }, new CharacterMove());
        Run(app, 5f);
        Assert.Equal(-5f, Place(app, diver).Y, 0.01f);
    }

    [Fact]
    public async Task ACharacterWadesWhereItCanStandAndWalksOutOnTheOtherSide()
    {
        await using var app = await StartAsync();
        Lake(app, Still, half: 12f, depth: 4f);
        // From land at -15 down to 3 m under water, level for 6 m, and up to land at 15: slopes of 3.5 m over 12.
        var tilt = MathF.Atan2(3.5f, 12f);
        var land = Box(new(MathF.Sqrt(12f * 12f + 3.5f * 3.5f) / 2f, 0.5f, 4f), 0f);
        var into = 0.5f / MathF.Cos(tilt);
        app.World.Spawn(new Transform(new(-9f, -1.25f - into, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -tilt)), new RigidBody(), land);
        app.World.Spawn(new Transform(new(9f, -1.25f - into, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, tilt)), new RigidBody(), land);
        app.World.Spawn(new Transform(new(0f, -3.5f, 0f)), new RigidBody(), Box(new(4f, 0.5f, 4f), 0f));
        var person = Person(app, new(-13f, 1.2f, 0f), walks: new(2f, 0f, 0f));

        var (stood, swam) = (float.MinValue, 0);
        float jerk = 0f, before = 0f;
        for (var i = 0; i < 13 * 60; i++)
        {
            app.Step(1.0 / 60);
            var (at, state) = (Place(app, person), app.World.Get<CharacterState>(person));
            if (at.X < 0f && state.GroundState == CharacterGroundState.OnGround) stood = at.X;
            if (state.GroundState == CharacterGroundState.InAir) swam++;
            if (i > 60) jerk = MathF.Max(jerk, MathF.Abs(at.Y - before));
            before = at.Y;
        }
        // The ground is 1.44 m deep, four fifths of the person, 6.7 m down the slope.
        Assert.InRange(stood, -8.8f, -7f);
        Assert.InRange(swam, 7 * 60, 10 * 60);
        Assert.True(jerk < 0.04f, $"moved {jerk} m up or down in one step");
        Assert.InRange(Place(app, person).X, 11.5f, 13.5f);
        Assert.Equal(CharacterGroundState.OnGround, app.World.Get<CharacterState>(person).GroundState);
    }

    [Fact]
    public async Task ACurrentCarriesASwimmerButNobodyWhoHasOnlyTheFeetWet()
    {
        await using var app = await StartAsync();
        Lake(app, new Water { WaveHeight = 0f, Flow = new(0f, 1.5f) });
        app.World.Spawn(new Transform(new(30f, -0.7f, 0f)), new RigidBody(), Box(new(10f, 0.5f, 40f), 0f));
        var swimmer = Person(app, default);
        var wader = Person(app, new(30f, 0.75f, 0f));
        Run(app, 10f);
        Assert.Equal(1.5f, app.World.Get<CharacterState>(swimmer).Velocity.Z, 0.15f);
        Assert.Equal(0f, Place(app, wader).Z, 0.01f);
    }

    [Fact]
    public async Task AVolumeOfPhysicsStillPushesACharacterInTheWater()
    {
        await using var app = await StartAsync();
        Lake(app, Still);
        app.World.Spawn(new Transform(), new Volume { HalfExtents = new(50f) }, new PhysicsVolume { Flags = PhysicsVolumeFlags.AffectCharacters, Acceleration = new(2f, 0f, 0f) });
        var person = Person(app, default);
        Run(app, 5f);
        Assert.True(Place(app, person).X > 1f);
        Assert.InRange(Place(app, person).Y + 0.9f, 0.25f, 0.45f);
    }
}
