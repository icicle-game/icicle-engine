using System.Numerics;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>How a figure lies, for the Game that stands its character up there.</summary>
/// <param name="Position">The ground under the hips of a figure that lies: the lowest point of the <see cref="RagdollPart"/> that all others hang on.</param>
/// <param name="Yaw">Radians around Y that a figure which looks along -Z has to be turned to stand up the shortest way: on its back it then looks to where its feet are, on its belly to where its head is.</param>
/// <param name="FaceUp">Whether it lies on its back.</param>
public readonly record struct RagdollPose(Vector3 Position, float Yaw, bool FaceUp)
{
    /// <summary>How the figure below <paramref name="ragdoll"/> is shown now, limp or not.</summary>
    public static RagdollPose Root(World world, Entity ragdoll)
    {
        ArgumentNullException.ThrowIfNull(world);
        var joint = FindRoot(world, ragdoll) ?? throw new InvalidOperationException($"Ragdoll {ragdoll} has no Joint with a RagdollPart below it.");
        var part = world.Get<RagdollPart>(joint);
        var place = Placement.Of(world, joint);
        var (from, to) = (place.Point(part.From), place.Point(part.To));
        var position = (from + to) * 0.5f;
        position.Y = MathF.Min(from.Y, to.Y) - part.Radius * place.Scale;

        var turned = TransformMath.MultiplyRotations(place.Rotation, Quaternion.Conjugate(Placement.Unit(part.Rest)));
        var up = Placement.Rotate(turned, Vector3.UnitY);
        var front = Placement.Rotate(turned, -Vector3.UnitZ);
        // The shortest turn that brings its head up; a figure on its head has no shortest one, and keeps its front.
        if (up.Y > -0.999f) front = Placement.Rotate(Placement.Unit(new Quaternion(-up.Z, 0f, up.X, 1f + up.Y)), front);
        return new RagdollPose(position, SimMath.Atan2(-front.X, -front.Z), Placement.Rotate(turned, -Vector3.UnitZ).Y > 0f);
    }

    private static Entity? FindRoot(World world, Entity entity)
    {
        if (world.Has<RagdollPart>(entity)) return entity;
        for (var child = world.FirstChild(entity); child is { } below; child = world.NextSibling(below))
        {
            if (!world.Has<Ragdoll>(below) && FindRoot(world, below) is { } root) return root;
        }
        return null;
    }
}
