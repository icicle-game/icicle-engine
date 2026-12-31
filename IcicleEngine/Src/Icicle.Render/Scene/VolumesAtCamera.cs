using System.Numerics;
using Icicle.Core;

namespace Icicle.Render;

/// <summary>
/// Volumes that end somewhere else than their shape says, such as water, which ends at its waves. The Plugin that draws such a thing
/// sets this Resource, so that the <see cref="PostProcess"/> and the <see cref="FogVolume"/> on its Entity begin where the thing does.
/// </summary>
public sealed class VolumesAtCamera : IResource<VolumesAtCamera>
{
    public static ResourceDefinition<VolumesAtCamera> Definition { get; } = ResourceDefinition.DefineObject<VolumesAtCamera>("icicle.VolumesAtCamera", state: false);

    /// <summary>The Volume of an Entity as a camera at a place meets it, and its matrix; null for one that is as its shape says.</summary>
    public required Func<World, Entity, Volume, Vector3, (Volume Volume, float[] Matrix)?> Find { get; init; }

    internal static List<PlacedVolume<T>> Place<T>(World world, List<PlacedVolume<T>> volumes, Func<Vector3> camera, Func<PlacedVolume<T>, Vector3, PlacedVolume<T>>? then = null)
    {
        if (volumes.Count == 0 || world.FindObjectResource<VolumesAtCamera>(Definition) is not { } at) return volumes;
        return volumes.ConvertAll(placed =>
        {
            if (at.Find(world, placed.Entity, placed.Volume, camera()) is not { } found) return placed;
            placed = placed with { Volume = found.Volume, Matrix = found.Matrix };
            return then is null ? placed : then(placed, camera());
        });
    }
}
