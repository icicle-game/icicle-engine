using System.Numerics;

namespace Icicle.Core;

/// <summary>
/// What a Camera shows for now in place of what its own Components say. A Cutscene and a <c>FollowCamera</c> write it, and none
/// of it is kept in a Scene. Who draws or hears goes by it; who plays goes by where the Camera is.
/// </summary>
[IcicleComponent("icicle.CameraShown", Derived = true)]
public partial record struct CameraShown
{
    /// <summary>Where the Camera looks from in place of where it is, when it has a <see cref="Turn"/>.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Place;
    /// <summary>Which way it looks from its <see cref="Place"/>; all 0 leaves it where it is.</summary>
    public Quaternion Turn;
    /// <summary>Angle that a perspective Camera sees from bottom to top in place of its own; 0 leaves its own.</summary>
    [IcicleField(Unit = "rad")]
    public float FovY;
    /// <summary>Another number than in the frame before says that the Camera jumped: nothing smears over the way, and the exposure fits at once.</summary>
    public uint Cut;
    /// <summary>A color over the picture, with how much of it as alpha: 1 shows nothing but the color. What later Cameras draw, such as the UI, is over it.</summary>
    [IcicleField(Color = true)]
    public Vector4 Cover;
    /// <summary>Width to height of the picture between two black bars; 0 for none.</summary>
    public float Bars;
    /// <summary>How much of the <see cref="Bars"/> has come in, from 0 to 1.</summary>
    public float BarsIn;

    /// <summary>Whether it looks from its <see cref="Place"/>.</summary>
    internal readonly bool IsElsewhere => Turn != default;

    /// <summary>Where the picture of <paramref name="camera"/> is seen from, and where its ears are, as a row-major 3x4 matrix.</summary>
    internal static ReadOnlySpan<float> EyeOf(Hierarchy hierarchy, Entity camera)
    {
        var world = (World)hierarchy;
        return world.TryGet(camera, out CameraShown shown) && shown.IsElsewhere
            ? TransformMath.GlobalMatrix(new Transform(shown.Place, shown.Turn))
            : TransformMath.PlacedMatrix(world, camera);
    }

    /// <summary>Says that <paramref name="camera"/> jumped in this Step, for whoever moves it there on purpose.</summary>
    public static void Jumped(World world, Entity camera)
    {
        world.TryGet(camera, out CameraShown shown);
        world.Set(camera, shown with { Cut = shown.Cut + 1 });
    }
}
