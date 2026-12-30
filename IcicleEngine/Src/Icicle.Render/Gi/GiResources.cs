using System.Numerics;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Gi;

namespace Icicle.Render;

public readonly record struct GiMeshSdfSummary(
    int DescriptorsUsed,
    int VoxelsUsed,
    ulong BytesUsed,
    ulong BytesCapacity);

public sealed record GiStats(
    bool Enabled,
    GiPreset Preset,
    int FrameIndex,
    int CascadeCount,
    int SdfResolution,
    float[] CascadeRadii,
    int[] ProbeDims,
    int TotalProbes,
    int RaysPerProbe,
    GiMeshSdfSummary MeshSdf);

/// <summary>Live GPU Global SDF + DDGI runtime owned by <see cref="GiPlugin"/> for the active GPU Session.</summary>
public sealed class GiRuntime : IGiProbeCountProvider, IDisposable
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<GiRuntime>("icicle.GiRuntime", state: false);

    private readonly Func<GiPreset, float[], (GlobalSdf GlobalSdf, DdgiCascade Ddgi)?> _init;
    private readonly Func<GiStats> _stats;

    public GlobalSdf? GlobalSdf { get; private set; }
    public DdgiCascade? Ddgi { get; private set; }
    public IReadOnlyList<IFrameFeature> Features { get; }
    public bool Enabled { get; set; }
    public float DebugProbeRadius { get; set; } = 0.15f;
    public int TotalProbes => Ddgi?.Stats().TotalProbes ?? 0;

    internal GiRuntime(
        IFrameFeature giFeature,
        bool initiallyEnabled,
        Func<GiPreset, float[], (GlobalSdf, DdgiCascade)?> init,
        Func<GiStats> stats)
    {
        Features = [giFeature];
        Enabled = initiallyEnabled;
        _init = init;
        _stats = stats;
    }

    public (GlobalSdf GlobalSdf, DdgiCascade Ddgi)? EnsureInitialized(GiPreset preset, float[] cascadeRadii)
    {
        if (GlobalSdf is not null && Ddgi is not null)
            return (GlobalSdf, Ddgi);
        var created = _init(preset, cascadeRadii);
        if (created is { } pair)
        {
            GlobalSdf = pair.GlobalSdf;
            Ddgi = pair.Ddgi;
        }
        return created;
    }

    public GiStats Stats() => _stats();

    public async Task ReadyAsync()
    {
        if (GlobalSdf is not null && Ddgi is not null)
        {
            await GlobalSdf.ReadyAsync().ConfigureAwait(false);
            await Ddgi.ReadyAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        Ddgi?.Dispose();
        GlobalSdf?.Dispose();
        Ddgi = null;
        GlobalSdf = null;
    }
}

/// <summary>How finely bounced light is computed: finer looks better, reaches farther and costs more.</summary>
public enum GiPreset
{
    /// <summary>2 cascades of 8 and 24 meters, each with 16 x 8 x 16 probes of 128 rays.</summary>
    Medium,
    /// <summary>1 cascade of 8 meters with 8 x 4 x 8 probes of 32 rays: coarse and fast, for automated tests.</summary>
    Test,
    /// <summary>2 cascades of 8 and 24 meters, each with 8 x 6 x 8 probes of 96 rays.</summary>
    Low,
    /// <summary>3 cascades of 8, 24 and 72 meters, each with 16 x 8 x 16 probes of 192 rays.</summary>
    High,
}

/// <summary>Light that bounces between surfaces around the Camera, computed while the Game runs, so it follows lights and things that move.</summary>
[IcicleResource("icicle.GlobalIllumination")]
public partial struct GlobalIllumination
{
    /// <summary>Computes the bounced light. Off, indirect light comes only from the sky and from lightmaps.</summary>
    public bool Enabled;
    /// <summary>How much is computed: the number of cascades, of probes and of rays.</summary>
    public GiPreset Preset;

    /// <summary>Multiplies the light that surfaces get from the probes.</summary>
    [IcicleField(Min = 0, Max = 16)]
    public float GiIntensity = 1f;

    /// <summary>The share of its former light that a probe keeps each frame. Higher is steadier, but follows changes more slowly.</summary>
    [IcicleField(Min = 0, Max = 0.99)]
    public float Hysteresis = 0.98f;

    /// <summary>How far off its surface a point looks the probes up, as a share of their spacing, so that the surface does not block its own light.</summary>
    [IcicleField(Min = 0, Max = 2)]
    public float NormalBias = 0.2f;

    /// <summary>How far toward the Camera a point looks the probes up, as a share of their spacing; it adds to <see cref="NormalBias"/>.</summary>
    [IcicleField(Min = 0, Max = 2)]
    public float ViewBias = 0.1f;

    /// <summary>Multiplies the light of every bounce after the first; 0 leaves one bounce.</summary>
    [IcicleField(Min = 0, Max = 2)]
    public float BounceIntensity = 1f;

    /// <summary>Moves probes out of walls and away from surfaces. Off, probes inside walls are left out instead.</summary>
    public bool RelocationEnabled = true;
    /// <summary>How far each cascade reaches from its middle, the finest first. 0 keeps the value of <see cref="Preset"/>. The lower presets have fewer cascades and use the first ones.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 CascadeRadii;

    /// <summary>Radius of the spheres that stand for probes in the View Mode <c>giProbes</c>.</summary>
    [IcicleField(Min = 0.01, Max = 2, Unit = "m")]
    public float DebugProbeRadius = 0.15f;
}

/// <summary>Scene-serializable <c>icicle.GlobalIllumination</c> resource settings.</summary>
public static class GiResources
{
    public static ResourceDefinition<GlobalIllumination> GlobalIllumination => global::Icicle.Render.GlobalIllumination.Definition;

    internal static ConsoleOverrides Console { get; } = new(GlobalIllumination, static field => $"gi.{field}");

    /// <summary>The settings to draw with: those of the Scene under what the Dev Console set.</summary>
    internal static GlobalIllumination Read(World world)
    {
        var words = world.GetResourceWords(GlobalIllumination);
        return global::Icicle.Render.GlobalIllumination.ReadRow(
            world.FindObjectResource<ConsoleValues>(ConsoleValues.Resource) is { } values ? Console.Over(values, words) : words, 0);
    }
}
