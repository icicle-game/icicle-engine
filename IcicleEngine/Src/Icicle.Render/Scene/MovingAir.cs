using System.Numerics;
using Icicle.Core;

namespace Icicle.Render;

/// <summary>What moves plants in the picture: the wind, and who walks past. A Plugin keeps it up to date; without one the air stands still.</summary>
public sealed class MovingAir : IResource<MovingAir>
{
    public const int MostPushers = 16;

    public static ResourceDefinition<MovingAir> Definition { get; } = ResourceDefinition.DefineObject<MovingAir>("icicle.movingAir", state: false);

    /// <summary>The wind along X and Z, in meters per second.</summary>
    public Vector2 Wind { get; set; }

    /// <summary>From 0 for an even wind to 1 for one that comes in gusts.</summary>
    public float Gusts { get; set; }

    /// <summary>Where somebody stands that pushes plants aside, and in W how many meters around; the first <see cref="MostPushers"/> count.</summary>
    public List<Vector4> Pushers { get; } = [];
}
