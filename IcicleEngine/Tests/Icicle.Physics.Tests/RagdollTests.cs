using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics.Tests;

public sealed class RagdollTests
{
    /// <summary>Numbers from -1 to 1 that are the same everywhere.</summary>
    private sealed class Dice(uint seed)
    {
        private uint _state = 2463534242u + seed * 7919u;

        public float Next()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return (_state >> 8) / 16777216f * 2f - 1f;
        }
    }

    private static void Run(App app, int steps)
    {
        for (var i = 0; i < steps; i++) app.Step(1.0 / 60.0);
    }

    [Fact]
    public async Task ALimpFigureFallsAndComesToRestOnTheGround()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        var person = RagdollFigure.Stand(app.World);
        Run(app, 30);
        Assert.Equal(0.86f, person.Shown("hips").Y, 0.03f);
        Assert.Equal(0f, app.World.Get<RagdollState>(person.Figure).Weight);

        person.GoLimp(new Vector3(0f, 0f, -2f));
        Run(app, 300);

        Assert.Equal(1f, app.World.Get<RagdollState>(person.Figure).Weight);
        Assert.InRange(person.Shown("hips").Y, 0.05f, 0.25f);
        Assert.InRange(person.Shown("head").Y, 0.02f, 0.35f);
        Assert.True(person.AtRest, "It still moves after five seconds.");
        // The limbs keep their length: the shin hangs 0.39 m below the hip.
        foreach (var part in RagdollFigure.Parts.Where(p => p.Parent is not null))
        {
            var length = Vector3.Distance(part.Joint, RagdollFigure.Parts.Single(p => p.Name == part.Parent).Joint);
            Assert.Equal(length, Vector3.Distance(person.Shown(part.Name), person.Shown(part.Parent!)), 0.00001f);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HoweverAFigureFallsItHoldsTogetherAndLiesStillWithinFiveSeconds(bool trips)
    {
        for (var seed = 0u; seed < 24; seed++)
        {
            await using var app = await RagdollFigure.StartAppAsync();
            var dice = new Dice(seed);
            var heading = Quaternion.CreateFromAxisAngle(Vector3.UnitY, dice.Next() * MathF.PI);
            var ahead = Vector3.Transform(-Vector3.UnitZ, heading);
            if (trips)
                app.World.Spawn(new Transform(ahead + new Vector3(0f, 0.25f, 0f), heading), new RigidBody(), new Collider { HalfExtents = new(2f, 0.25f, 0.25f), Friction = 0.6f });
            var person = RagdollFigure.Stand(app.World, turned: heading);
            Run(app, 2);
            person.GoLimp(ahead * (3f + dice.Next()));

            var stretch = 0f;
            for (var i = 0; i < 300; i++)
            {
                app.Step(1.0 / 60.0);
                stretch = MathF.Max(stretch, person.Stretch);
            }

            Assert.True(person.AtRest, $"Seed {seed} still moves.");
            Assert.True(stretch < 0.06f, $"Seed {seed} came apart by {stretch} m.");
            Assert.True(person.BeyondLimits < 3f, $"Seed {seed} lies {person.BeyondLimits} degrees beyond a limit.");
            Assert.InRange(person.Shown("hips").Y, 0.05f, 0.8f);
        }
    }

    [Fact]
    public async Task AKneeBendsBackwardsOnly()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        app.World.SetResource(new Gravity { Value = Vector3.Zero });
        var person = RagdollFigure.Stand(app.World, new Vector3(0f, 3f, 0f));
        person.GoLimp();
        var bodies = (PhysicsWorld)app.World.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
        var (least, most) = (0f, 0f);
        foreach (var turn in (float[])[-3f, 6f])
        {
            Run(app, 1);
            bodies.AddImpulse(person.Joints["left_shin"], Vector3.Zero, new Vector3(turn, 0f, 0f));
            for (var i = 0; i < 120; i++)
            {
                Run(app, 1);
                var bend = person.AnglesOf("left_shin").Bend;
                (least, most) = (MathF.Min(least, bend), MathF.Max(most, bend));
            }
        }

        Assert.InRange(least, -150f, -120f);
        Assert.InRange(most, 0f, 15f);
    }

    private static Dictionary<string, Vector3> Shown(RagdollFigure person) => RagdollFigure.Parts.ToDictionary(p => p.Name, p => person.Shown(p.Name));

    private static float Furthest(Dictionary<string, Vector3> from, Dictionary<string, Vector3> to) => from.Max(at => Vector3.Distance(at.Value, to[at.Key]));

    [Fact]
    public async Task AFigureThatFallsWhileItRunsGoesOnFromWhereItIsShown()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        var person = RagdollFigure.Stand(app.World);
        var running = new Vector3(0f, 0f, -4.5f);
        app.World.Set(person.Player, new CharacterMove { Velocity = running });
        for (var i = 0; i < 100; i++) app.Step(1.0 / 144.0);
        var before = Shown(person);
        app.Step(1.0 / 144.0);
        Assert.Equal(4.5f / 144f, Furthest(before, Shown(person)), 0.001f);

        person.GoLimp(running);
        for (var i = 0; i < 6; i++)
        {
            before = Shown(person);
            app.Step(1.0 / 144.0);
            Assert.InRange(Furthest(before, Shown(person)), 0.02f, 4.5f / 60f);
        }
    }

    [Fact]
    public async Task AFigureStaysWhereItLiesWhenItsCharacterIsBroughtToItAndGoesBackToItsPose()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        var world = app.World;
        var person = RagdollFigure.Stand(world);
        Run(app, 10);
        var stood = Shown(person);
        person.GoLimp(new Vector3(0f, 0f, -3f));
        Run(app, 300);
        var lay = Shown(person);
        var hips = lay["hips"];
        Assert.InRange(Vector3.Distance(hips, stood["hips"]), 0.9f, 3f);

        world.Set(person.Player, new Transform(new Vector3(hips.X, RagdollFigure.Standing, hips.Z)));
        person.Recover();
        app.Step(1.0 / 144.0);
        Assert.InRange(Furthest(lay, Shown(person)), 0f, 0.005f);

        var frames = 1;
        while (world.Get<RagdollState>(person.Figure).Weight > 0f)
        {
            var before = Shown(person);
            app.Step(1.0 / 144.0);
            frames++;
            Assert.InRange(Furthest(before, Shown(person)), 0f, 0.1f);
        }
        Assert.InRange(frames / 144f, 0.3f, 0.33f);
        // Nothing animates this figure, so every Joint is back in the pose the Scene gave it.
        var shift = new Vector3(hips.X, 0f, hips.Z) - stood["hips"] with { Y = 0f };
        foreach (var (name, at) in stood) Assert.InRange(Vector3.Distance(at + shift, person.Shown(name)), 0f, 0.02f);
    }

    [Fact]
    public async Task TheCharacterOfALimpFigureIsOutOfPhysicsUntilTheFigureGetsUp()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        var world = app.World;
        var person = RagdollFigure.Stand(world);
        Run(app, 10);
        var physics = world.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
        Assert.Equal((1, 1, 0), (physics.GetStats().Characters, physics.GetStats().Bodies, physics.GetStats().Joints));

        person.GoLimp();
        world.Set(person.Player, new CharacterMove { Velocity = new Vector3(3f, 0f, 0f) });
        Run(app, 60);
        Assert.Equal((0, 12, 10), (physics.GetStats().Characters, physics.GetStats().Bodies, physics.GetStats().Joints));
        Assert.Equal(0f, person.World.Get<Transform>(person.Player).Translation.X);
        // What finds the figure names the Joint.
        Assert.Contains(person.Joints["hips"], physics.OverlapPoint(person.Shown("hips")));

        person.Recover();
        Run(app, 60);
        Assert.Equal((1, 1, 0), (physics.GetStats().Characters, physics.GetStats().Bodies, physics.GetStats().Joints));
        Assert.InRange(world.Get<Transform>(person.Player).Translation.X, 2.5f, 3.1f);
        Assert.Equal(CharacterGroundState.OnGround, world.Get<CharacterState>(person.Player).GroundState);

        person.GoLimp();
        Run(app, 5);
        world.Despawn(person.Player);
        Run(app, 2);
        Assert.Equal((0, 1, 0), (physics.GetStats().Characters, physics.GetStats().Bodies, physics.GetStats().Joints));
    }

    [Theory]
    [InlineData(1.2f, false)]
    [InlineData(1f, true)]
    public async Task ALargeFigureAndOneThatStartsInAWallComeToRestToo(float scale, bool inWall)
    {
        await using var app = await RagdollFigure.StartAppAsync();
        if (inWall) app.World.Spawn(new Transform(new Vector3(0.45f, 1f, 0f)), new RigidBody(), new Collider { HalfExtents = new(0.2f, 1f, 2f) });
        var person = RagdollFigure.Stand(app.World, scale: scale);
        Run(app, 5);
        person.GoLimp(new Vector3(0f, 0f, -2f));
        var stretch = 0f;
        for (var i = 0; i < 300; i++)
        {
            Run(app, 1);
            stretch = MathF.Max(stretch, person.Stretch);
        }

        Assert.True(person.AtRest, "It still moves.");
        Assert.InRange(stretch, 0f, inWall ? 0.2f : 0.06f * scale);
        Assert.InRange(person.Shown("hips").Y, 0.05f * scale, 0.5f);
        Assert.Equal(0.39f * scale, Vector3.Distance(person.Shown("left_leg"), person.Shown("left_shin")), 0.0001f);
    }

    [Fact]
    public async Task TheSameFallEndsInTheSameWorld()
    {
        static async Task<string> FallAsync()
        {
            await using var app = await RagdollFigure.StartAppAsync();
            var people = Enumerable.Range(0, 3).Select(i => RagdollFigure.Stand(app.World, new Vector3(i * 0.7f, 0f, 0f))).ToArray();
            Run(app, 5);
            foreach (var person in people) person.GoLimp(new Vector3(-1f, 0f, -2f));
            Run(app, 90);
            people[1].Recover();
            Run(app, 40);
            return WorldHasher.Compute(app.World).Hash;
        }

        Assert.Equal(await FallAsync(), await FallAsync());
    }

    [Fact]
    public async Task AFigureThatCannotFallSaysWhy()
    {
        async Task<string> FailAsync(Action<World, RagdollFigure> spoil)
        {
            await using var app = await RagdollFigure.StartAppAsync();
            var person = RagdollFigure.Stand(app.World);
            Run(app, 1);
            spoil(app.World, person);
            person.GoLimp();
            return Assert.ThrowsAny<Exception>(() => Run(app, 1)).ToString();
        }
        static Action<World, RagdollFigure> Change(string joint, Func<RagdollPart, RagdollPart> change) =>
            (world, person) => world.Set(person.Joints[joint], change(world.Get<RagdollPart>(person.Joints[joint])));

        Assert.Contains("no Joint with a RagdollPart", await FailAsync(static (world, person) =>
        {
            foreach (var joint in person.Joints.Values) world.Remove<RagdollPart>(joint);
        }));
        Assert.Contains("one RagdollPart that all others hang on", await FailAsync(static (world, person) => world.Remove<RagdollPart>(person.Joints["hips"])));
        Assert.Contains("needs a mass above 0", await FailAsync(Change("head", part => part with { Mass = 0f })));
        Assert.Contains("needs a radius above 0", await FailAsync(Change("head", part => part with { Radius = -1f })));
        Assert.Contains("bendMin above its bendMax", await FailAsync(Change("head", part => part with { BendMin = 1f, BendMax = 0f })));
        Assert.Contains("axis that runs along its length", await FailAsync(Change("head", part => part with { Axis = Vector3.UnitY })));
        Assert.Contains("non-finite", await FailAsync(Change("head", part => part with { Twist = float.NaN })));
        Assert.Contains("the same scale along all axes", await FailAsync(static (world, person) =>
            world.Set(person.Figure, world.Get<Transform>(person.Figure) with { Scale = new Vector3(1f, 2f, 1f) })));
    }

    /// <summary>Whether the model is in meters or centimeters, and whichever of the two bodies the part is.</summary>
    [Theory]
    [InlineData(1f, false)]
    [InlineData(1f, true)]
    [InlineData(100f, false)]
    [InlineData(100f, true)]
    public async Task AJointHoldsAPartOfALimpFigureInTheSpaceOfItsEntity(float units, bool isFirst)
    {
        await using var app = await RagdollFigure.StartAppAsync();
        var world = app.World;
        world.SetResource(new Gravity { Value = Vector3.Zero });
        var person = RagdollFigure.Stand(world, new Vector3(0f, 2f, 0f), units: units);
        var (hand, wrist, hook) = (person.Joints["left_forearm"], new Vector3(0f, -0.28f, 0f) * units, new Vector3(-0.225f, 2.835f, 0f));
        // It touches nothing, or it would push the character away that it is in.
        var beam = world.Spawn(new Transform(hook), new RigidBody(), new Collider { HalfExtents = new(0.02f), Mask = 0u });
        // The joint waits until there is something to hold.
        world.Spawn(isFirst
            ? new PhysicsJoint { Kind = PhysicsJointKind.Hinge, BodyA = hand, AnchorA = wrist, BodyB = beam, AxisA = Vector3.UnitZ, AxisB = Vector3.UnitZ }
            : new PhysicsJoint { Kind = PhysicsJointKind.Hinge, BodyA = beam, BodyB = hand, AnchorB = wrist, AxisA = Vector3.UnitZ, AxisB = Vector3.UnitZ });
        Run(app, 5);
        Assert.Equal(0, world.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!.GetStats().Joints);

        // It swings around its wrist, and only around the axis.
        person.GoLimp(new Vector3(0.5f, 0f, 0f));
        for (var i = 0; i < 60; i++)
        {
            Run(app, 1);
            Assert.InRange(Vector3.Distance(hook, person.Shown("left_forearm", wrist)), 0f, 0.005f);
            Assert.Equal(1f, (person.Shown("left_forearm", Vector3.UnitZ * units) - person.Shown("left_forearm")).Z, 0.001f);
        }
        Assert.InRange(person.Shown("left_forearm").X, hook.X + 0.1f, hook.X + 0.28f);
    }

    [Theory]
    [InlineData("no gravity")]
    [InlineData("a gravity of its own")]
    [InlineData("wind")]
    [InlineData("a fluid")]
    [InlineData("not for its group")]
    public async Task ALimpFigureFeelsAPhysicsVolume(string what)
    {
        var (volume, acceleration) = what switch
        {
            "no gravity" => (new PhysicsVolume { GravityScale = 0f }, Vector3.Zero),
            "a gravity of its own" => (new PhysicsVolume { Flags = PhysicsVolumeFlags.OverrideGravity, Gravity = new(0f, 2f, 0f) }, new Vector3(0f, 2f, 0f)),
            "wind" => (new PhysicsVolume { GravityScale = 0f, Acceleration = new(4f, 0f, 1f) }, new Vector3(4f, 0f, 1f)),
            "a fluid" => (new PhysicsVolume { Flags = PhysicsVolumeFlags.Fluid, Buoyancy = 1f }, Vector3.Zero),
            _ => (new PhysicsVolume { GravityScale = 0f, FilterMask = 2u }, new Vector3(0f, -9.81f, 0f)),
        };
        await using var app = await RagdollFigure.StartAppAsync();
        var place = app.World.Spawn(new Transform(new Vector3(0f, 50f, 0f)), new Volume { HalfExtents = new(40f) }, volume);
        var person = RagdollFigure.Stand(app.World, new Vector3(0f, 50f, 0f));
        person.GoLimp();
        Run(app, 30);
        // Half a second, in which the damping of a body takes 1.2 % away.
        foreach (var joint in person.Joints.Values) Assert.True(Vector3.Distance(acceleration * 0.494f, app.World.Get<Velocity>(joint).Linear) < 0.01f, $"{what}: {app.World.Get<Velocity>(joint).Linear}");

        app.World.Despawn(place);
        Run(app, 30);
        Assert.Equal(-9.81f * 0.494f, app.World.Get<Velocity>(person.Joints["head"]).Linear.Y - acceleration.Y * 0.494f * 0.975f, 0.02f);
    }

    [Fact]
    public async Task AVolumeWithDragSlowsALimpFigureDown()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        app.World.Spawn(new Transform(new Vector3(0f, 50f, 0f)), new Volume { HalfExtents = new(40f) }, new PhysicsVolume { GravityScale = 0f, LinearDrag = 2f });
        var person = RagdollFigure.Stand(app.World, new Vector3(0f, 50f, 0f));
        person.GoLimp(new Vector3(3f, 0f, 0f));
        Run(app, 60);
        // By 2.05 per second for one second.
        Assert.Equal(3f * MathF.Exp(-2.05f), app.World.Get<Velocity>(person.Joints["torso"]).Linear.X, 0.02f);
    }

    [Fact]
    public async Task AGamePushesAPartOfALimpFigureLikeAnyBody()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        var world = app.World;
        world.SetResource(new Gravity { Value = Vector3.Zero });
        var person = RagdollFigure.Stand(world, new Vector3(0f, 5f, 0f));
        float Momentum() => RagdollFigure.Parts.Sum(part => part.Mass * world.Get<Velocity>(person.Joints[part.Name]).Linear.X);

        person.GoLimp();
        world.Set(person.Joints["torso"], new ExternalImpulse { Linear = new(70f, 0f, 0f) });
        Run(app, 1);
        Assert.Equal(70f, Momentum(), 0.2f);
        Assert.Equal(Vector3.Zero, world.Get<ExternalImpulse>(person.Joints["torso"]).Linear);

        world.Set(person.Joints["hips"], new ExternalForce { Force = new(-140f, 0f, 0f) });
        Run(app, 30);
        Assert.Equal(0f, Momentum(), 2f);
    }

    [Fact]
    public async Task ALimpFigureTakesOverChanges()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        var world = app.World;
        var person = RagdollFigure.Stand(world);
        world.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Point, BodyB = person.Joints["left_forearm"], AnchorA = new Vector3(0f, 2.5f, 0f), Flags = PhysicsJointFlags.FixedToWorld });
        person.GoLimp();
        Run(app, 300);
        var physics = world.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;

        // A Collider without a RigidBody is nothing to the physics, and the Joint keeps its body.
        world.Set(person.Joints["torso"], new Collider());
        world.Set(person.Joints["head"], world.Get<RagdollPart>(person.Joints["head"]) with { Radius = 0.2f });
        var before = Shown(person);
        Run(app, 1);
        Assert.InRange(Furthest(before, Shown(person)), 0f, 0.02f);
        Assert.Equal((12, 11), (physics.GetStats().Bodies, physics.GetStats().Joints));

        world.Despawn(person.Joints["left_shin"]);
        Run(app, 1);
        Assert.Equal((11, 10), (physics.GetStats().Bodies, physics.GetStats().Joints));
    }

    [Fact]
    public async Task AFigureThatStandsCostsNoMemoryPerStep()
    {
        await using var app = await RagdollFigure.StartAppAsync();
        long PerStep()
        {
            Run(app, 30);
            return Allocations.Measure(() => app.Step(1.0 / 60.0));
        }
        var without = PerStep();
        for (var i = 0; i < 20; i++) app.World.Spawn(new Transform(new Vector3(i, 0f, 5f)), new Ragdoll());
        Assert.Equal(without, PerStep());
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(90f, true)]
    [InlineData(-90f, false)]
    [InlineData(70f, true)]
    public async Task TheRootOfALyingFigureSaysWhereAndHowItWouldStandUp(float leanBack, bool faceUp)
    {
        await using var app = await RagdollFigure.StartAppAsync();
        // Whichever way it falls over, it gets up looking where it looked before: on its back towards its feet, on its belly towards its head.
        const float Yaw = 0.8f;
        var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Yaw) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, leanBack * MathF.PI / 180f);
        var person = RagdollFigure.Stand(app.World, new Vector3(3f, 2f, 1f), turned: turned);

        var root = RagdollPose.Root(app.World, person.Figure);

        Assert.Equal(faceUp, root.FaceUp);
        Assert.Equal(Yaw, root.Yaw, 0.001f);
        // The figure turns around its feet, which are at (3, 2, 1); its hips are 0.86 m away and 0.12 m thick around their middle.
        var hips = new Vector3(3f, 2f, 1f) + Vector3.Transform(new Vector3(0f, 0.86f, 0f), turned);
        Assert.InRange(Vector3.Distance(hips - new Vector3(0f, 0.12f, 0f), root.Position), 0f, 0.0001f);

        var empty = app.World.Spawn(new Transform(Vector3.Zero), new Ragdoll());
        Assert.Contains("no Joint with a RagdollPart", Assert.Throws<InvalidOperationException>(() => RagdollPose.Root(app.World, empty)).Message);
    }
}
