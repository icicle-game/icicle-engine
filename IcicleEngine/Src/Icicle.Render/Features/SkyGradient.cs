using System.Numerics;

namespace Icicle.Render.Features;

/// <summary>
/// The sky of <see cref="SkyEnvironment"/> without its sun, by how far up one looks, with the clouds spread evenly:
/// what the ambient light and the reflections are made of. The visible sky has the clouds one by one, in <see cref="SkyFeature"/>.
/// </summary>
internal readonly record struct SkyGradient(Vector3 Zenith, Vector3 Horizon, Vector3 Ground, Vector3 Clouds, float Cover)
{
    /// <summary>Where clouds set in over the horizon, and from where on they are all there, as the height of the direction.</summary>
    public const float CloudsFrom = 0.03f, CloudsTo = 0.35f;
    /// <summary>A thick cloud is this much of the mean of the sky.</summary>
    private const float Shade = 0.6f;

    public static SkyGradient Of(SkySettings sky) => new(
        sky.ZenithColor, sky.HorizonColor, sky.GroundColor,
        0.5f * (sky.CloudColor + ShadeOf(sky)),
        sky.Mode is SkyMode.Solid ? 0f : Math.Clamp(sky.CloudCover, 0f, 1f));

    /// <summary>The color of a cloud that lets no sunlight through.</summary>
    public static Vector3 ShadeOf(SkySettings sky) => 0.5f * Shade * (sky.ZenithColor + sky.HorizonColor);

    /// <summary>The light from above.</summary>
    public Vector3 Mean => Vector3.Lerp(0.5f * (Zenith + Horizon), Clouds, Cover);

    public Vector3 At(float up)
    {
        if (up < 0f) return Vector3.Lerp(Horizon, Ground, MathF.Pow(Math.Clamp(-up, 0f, 1f), 0.45f));
        var t = Math.Clamp((up - CloudsFrom) / (CloudsTo - CloudsFrom), 0f, 1f);
        return Vector3.Lerp(Vector3.Lerp(Horizon, Zenith, MathF.Pow(Math.Clamp(up, 0f, 1f), 0.55f)), Clouds, Cover * t * t * (3f - 2f * t));
    }
}
