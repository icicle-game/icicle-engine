using System.Numerics;

namespace Icicle.Core;

/// <summary>
/// What a Camera shows for now in place of what its own Components say. A Cutscene and a <c>FollowCamera</c> write it, and none
/// of it is kept in a Scene.
/// </summary>
[IcicleComponent("icicle.CameraShown", Derived = true)]
public partial record struct CameraShown
{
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

    /// <summary>Says that <paramref name="camera"/> jumped in this Step, for whoever moves it there on purpose.</summary>
    public static void Jumped(World world, Entity camera)
    {
        world.TryGet(camera, out CameraShown shown);
        world.Set(camera, shown with { Cut = shown.Cut + 1 });
    }
}
