using System.Numerics;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics.Jolt;
using Icicle.Vrm;

namespace Icicle.Physics.Tests;

/// <summary>A person of 70 kg and 1.8 m that looks along -Z, on a floor at height 0: a character, the figure below it, and eleven Joints.</summary>
internal sealed class RagdollFigure
{
    private const float Degree = MathF.PI / 180f;

    /// <summary>Where the middle of the character is above the ground it stands on.</summary>
    public const float Standing = 0.9f;

    public static readonly (string Name, string? Parent, Vector3 Joint, Vector3 From, Vector3 To, float Radius, float Mass, float BendMin, float BendMax, float Side, float Twist)[] Parts =
    [
        ("hips", null, new(0f, 0.86f, 0f), new(-0.06f, 0f, 0f), new(0.06f, 0f, 0f), 0.12f, 10f, 0f, 0f, 0f, 0f),
        ("torso", "hips", new(0f, 0.92f, 0f), new(0f, 0.10f, 0f), new(0f, 0.42f, 0f), 0.14f, 25f, -20f, 30f, 20f, 20f),
        ("head", "torso", new(0f, 1.48f, 0f), new(0f, 0.10f, 0f), new(0f, 0.18f, 0f), 0.12f, 5.6f, -40f, 40f, 35f, 50f),
        ("left_arm", "torso", new(-0.225f, 1.375f, 0f), default, new(0f, -0.26f, 0f), 0.055f, 2f, -40f, 130f, 80f, 45f),
        ("left_forearm", "left_arm", new(-0.225f, 1.115f, 0f), default, new(0f, -0.28f, 0f), 0.045f, 1.6f, 0f, 140f, 0f, 10f),
        ("right_arm", "torso", new(0.225f, 1.375f, 0f), default, new(0f, -0.26f, 0f), 0.055f, 2f, -40f, 130f, 80f, 45f),
        ("right_forearm", "right_arm", new(0.225f, 1.115f, 0f), default, new(0f, -0.28f, 0f), 0.045f, 1.6f, 0f, 140f, 0f, 10f),
        ("left_leg", "hips", new(-0.09f, 0.81f, 0f), default, new(0f, -0.39f, 0f), 0.075f, 8f, -30f, 110f, 35f, 25f),
        ("left_shin", "left_leg", new(-0.09f, 0.42f, 0f), default, new(0f, -0.37f, 0f), 0.055f, 4.3f, -135f, 0f, 0f, 5f),
        ("right_leg", "hips", new(0.09f, 0.81f, 0f), default, new(0f, -0.39f, 0f), 0.075f, 8f, -30f, 110f, 35f, 25f),
        ("right_shin", "right_leg", new(0.09f, 0.42f, 0f), default, new(0f, -0.37f, 0f), 0.055f, 4.3f, -135f, 0f, 0f, 5f),
    ];

    public required World World { get; init; }
    public required Entity Player { get; init; }
    public required Entity Figure { get; init; }
    public Dictionary<string, Entity> Joints { get; } = [];

    public static async Task<App> StartAppAsync()
    {
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance, JoltPhysicsPlugin.Instance, RagdollPlugin.Plugin],
            ExecutorMode: ExecutorMode.Single,
            Ambiguity: AmbiguityPolicy.Error));
        await app.StartAsync();
        app.World.Spawn(new Transform(new Vector3(0f, -0.5f, 0f)), new RigidBody(), new Collider { HalfExtents = new(50f, 0.5f, 50f), Friction = 0.6f });
        return app;
    }

    /// <summary>A figure <paramref name="scale"/> times as tall, modelled in units of which <paramref name="units"/> make a meter.</summary>
    public static RagdollFigure Stand(World world, Vector3 at = default, float scale = 1f, Quaternion? turned = null, float units = 1f)
    {
        var player = world.Spawn(
            new Transform(at + new Vector3(0f, Standing * scale, 0f)),
            new CharacterController { Radius = 0.3f * scale, HalfHeight = 0.6f * scale });
        var figure = world.Spawn(new Transform(new Vector3(0f, -Standing * scale, 0f), turned ?? Quaternion.Identity, new Vector3(scale / units)), new ChildOf(player), new Ragdoll());
        var made = new RagdollFigure { World = world, Player = player, Figure = figure };
        var places = Parts.ToDictionary(p => p.Name, p => p.Joint);
        foreach (var part in Parts)
        {
            made.Joints[part.Name] = world.Spawn(
                new Transform((part.Joint - (part.Parent is null ? default : places[part.Parent])) * units),
                new ChildOf(part.Parent is null ? figure : made.Joints[part.Parent]),
                new RagdollPart
                {
                    From = part.From * units, To = part.To * units, Radius = part.Radius * units, Mass = part.Mass,
                    BendMin = part.BendMin * Degree, BendMax = part.BendMax * Degree, Side = part.Side * Degree, Twist = part.Twist * Degree,
                });
        }
        return made;
    }

    public void GoLimp(Vector3 velocity = default) => World.Set(Figure, World.Get<Ragdoll>(Figure) with { Limp = true, Velocity = velocity });

    public void Recover() => World.Set(Figure, World.Get<Ragdoll>(Figure) with { Limp = false });

    /// <summary>Where the Joint is shown, or a point in its space.</summary>
    public Vector3 Shown(string joint, Vector3 point = default)
    {
        var m = (float[])World.Get(Joints[joint], CoreComponents.GlobalTransform)!["matrix"]!;
        return new Vector3(
            m[0] * point.X + m[1] * point.Y + m[2] * point.Z + m[3],
            m[4] * point.X + m[5] * point.Y + m[6] * point.Z + m[7],
            m[8] * point.X + m[9] * point.Y + m[10] * point.Z + m[11]);
    }

    /// <summary>The largest gap in meters between a Joint and where the part above holds it, in the physics.</summary>
    public float Stretch => Parts.Where(p => p.Parent is not null).Max(part =>
    {
        var (above, own) = (World.Get<StepPoses>(Joints[part.Parent!]), World.Get<StepPoses>(Joints[part.Name]));
        var held = above.Translation + Vector3.Transform((part.Joint - Parts.Single(p => p.Name == part.Parent).Joint) * World.Get<Transform>(Figure).Scale.X, above.Rotation);
        return Vector3.Distance(held, own.Translation);
    });

    /// <summary>By how many degrees the joint that is furthest beyond its limits is beyond them.</summary>
    public float BeyondLimits => Parts.Where(p => p.Parent is not null).Max(part =>
    {
        var (bend, side) = AnglesOf(part.Name);
        return MathF.Max(side - part.Side, side > 45f ? 0f : MathF.Max(bend - part.BendMax, part.BendMin - bend));
    });

    /// <summary>In degrees, how far a part is bent around X as the part above sees it, and how far it swings to either side of that.</summary>
    public (float Bend, float Side) AnglesOf(string name)
    {
        var part = Parts.Single(p => p.Name == name);
        var turned = Quaternion.Inverse(World.Get<StepPoses>(Joints[part.Parent!]).Rotation) * World.Get<StepPoses>(Joints[name]).Rotation;
        var along = MathF.Sign(part.To.Y) * Vector3.Transform(new Vector3(0f, MathF.Sign(part.To.Y), 0f), turned);
        return (MathF.Atan2(along.Z, along.Y) / Degree, MathF.Asin(Math.Clamp(MathF.Abs(along.X), 0f, 1f)) / Degree);
    }

    /// <summary>True when every part has come to rest.</summary>
    public bool AtRest => Joints.Values.All(joint => World.Get<Velocity>(joint) is { } v && v.Linear == Vector3.Zero && v.Angular == Vector3.Zero);
}
