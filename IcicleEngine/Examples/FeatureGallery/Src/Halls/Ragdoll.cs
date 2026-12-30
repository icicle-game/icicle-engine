using System;
using System.Numerics;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;

public enum FallerAct
{
    /// <summary>Waits at its place for a push.</summary>
    Stands,
    /// <summary>Falls, and then lies until it has been still for a moment.</summary>
    Lies,
    /// <summary>Gets up with the clip for the side it lies on.</summary>
    Rises,
    /// <summary>Walks back to its place.</summary>
    Returns,
}

/// <summary>A character at the top of the stairs whose figure is pushed over, falls limp, and gets up where it lies.</summary>
[IcicleComponent("gallery.Faller")]
public partial struct Faller
{
    /// <summary>The Entity below it with the Animation Player and the Ragdoll.</summary>
    public Entity Figure;
    public FallerAct Act;

    /// <summary>Seconds it has done that; of lying, those without a move.</summary>
    public float Since;
    public uint Falls;

    /// <summary>Where it stands and goes back to. The first Step writes it.</summary>
    public Vector3 Home;
}

/// <summary>
/// A push makes the figure limp, and physics lets it tumble down the stairs. Once it lies still, its character is moved to it and
/// the figure blends from the way it lies into a clip that starts just so: one for its back, one for its belly.
/// </summary>
public static class RagdollHall
{
    // The places of the parameters in Assets/Ragdoll/Animations/faller.animgraph.
    private const int SpeedParam = 0;
    private const int OnBackParam = 1;
    private const int OnBellyParam = 2;

    /// <summary>Meters from the middle of the character to the ground below it.</summary>
    private const float Middle = 0.92f;

    /// <summary>Seconds the clips take that get it up.</summary>
    private const float Rise = 2.1f;

    /// <summary>The stairs are in the group 1, so that a ray for the ground does not find the figure that lies on it.</summary>
    private const uint Ground = 1;

    public static IDefinedEntry[] Entries => [Faller.Definition, FallSystem];

    private static readonly SystemDefinition FallSystem = SystemDefinition.Define(
        "gallery.fall",
        on: CoreSchedules.FixedUpdate,
        before: [PhysicsPlugin.PhysicsSetId],
        run: static (World world, InputStateStore input, TimeData time, ScreenPrinter screen, ResMut<PhysicsQueries> physics, Query<Mut<Faller>, Mut<Transform>, Mut<CharacterMove>> fallers,
            Query<Mut<Ragdoll>, Mut<AnimationController>> figures, Query<RagdollPart, Velocity> parts) =>
        {
            foreach (var (row, at, move) in fallers)
            {
                var faller = row.Value;
                if (!figures.TryGet(faller.Figure, out var ragdoll, out var graph)) continue;
                if (faller.Home == default) faller.Home = at.Value.Translation;
                faller.Since += time.Dt;
                var (act, walk) = (faller.Act, Vector3.Zero);
                switch (act)
                {
                    case FallerAct.Stands when input.JustPressed("push"):
                        // Down the stairs first, then on its back, and so on.
                        var push = faller.Falls++ % 2 == 0 ? new Vector3(0.3f, 0.6f, -3f) : new Vector3(0.2f, 0.4f, 2.2f);
                        #region fall
                        ragdoll.Value = ragdoll.Value with { Limp = true, Velocity = push };
                        #endregion
                        act = FallerAct.Lies;
                        break;

                    case FallerAct.Lies:
                        foreach (var (_, velocity) in parts)
                        {
                            if (velocity.Linear.Length() > 0.1f) faller.Since = 0f;
                        }
                        if (faller.Since < 1.2f) break;
                        #region get up
                        var lies = RagdollPose.Root(world, faller.Figure);
                        var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, lies.Yaw);
                        // Both clips end above the feet, which is not where the hips lie.
                        var stands = lies.Position + Vector3.Transform(new Vector3(0f, 0f, lies.FaceUp ? -0.36f : 0.24f), turned);
                        var ground = physics.Value.Raycast(stands + Vector3.UnitY, -Vector3.UnitY, 3f, new PhysicsQueryFilter(Ground))?.Point ?? stands;
                        at.Value = at.Value with { Translation = ground + new Vector3(0f, Middle, 0f), Rotation = turned };
                        ragdoll.Value = ragdoll.Value with { Limp = false };
                        graph.Value = graph.Value.WithParam(lies.FaceUp ? OnBackParam : OnBellyParam, 1f);
                        #endregion
                        act = FallerAct.Rises;
                        break;

                    case FallerAct.Rises when faller.Since >= Rise:
                        graph.Value = graph.Value.WithParam(OnBackParam, 0f).WithParam(OnBellyParam, 0f);
                        act = FallerAct.Returns;
                        break;

                    case FallerAct.Returns:
                        var way = (faller.Home - at.Value.Translation) with { Y = 0f };
                        var there = way.Length() < 0.05f;
                        if (!there) walk = Vector3.Normalize(way) * MathF.Min(1.5f, way.Length() * 4f);
                        var ahead = there ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-way.X, -way.Z));
                        at.Value = at.Value with { Rotation = Quaternion.Slerp(at.Value.Rotation, ahead, 1f - MathF.Exp(-8f * time.Dt)) };
                        if (there && MathF.Abs(at.Value.Rotation.W) > 0.9999f) act = FallerAct.Stands;
                        break;
                }
                if (act != faller.Act) (faller.Act, faller.Since) = (act, 0f);
                move.Value = new CharacterMove { Velocity = walk };
                var stride = graph.Value.GetParam(SpeedParam);
                graph.Value = graph.Value.WithParam(SpeedParam, float.Lerp(stride, walk.Length(), 1f - MathF.Exp(-10f * time.Dt)));
                row.Value = faller;
                if (act == FallerAct.Stands) screen.Print("Space: push it", key: "gallery.status", seconds: 0);
            }
        });
}
