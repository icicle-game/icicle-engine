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

public enum GiPreset
{
    Medium,
    Test,
    Low,
    High,
}

[IcicleResource("icicle.GlobalIllumination")]
public partial struct GlobalIllumination
{
    public bool Enabled;
    public GiPreset Preset;

    [IcicleField(Min = 0, Max = 16)]
    public float GiIntensity = 1f;

    [IcicleField(Min = 0, Max = 0.99)]
    public float Hysteresis = 0.98f;

    [IcicleField(Min = 0, Max = 2)]
    public float NormalBias = 0.2f;

    [IcicleField(Min = 0, Max = 2)]
    public float ViewBias = 0.1f;

    [IcicleField(Min = 0, Max = 2)]
    public float BounceIntensity = 1f;

    public bool RelocationEnabled = true;
    public Vector4 CascadeRadii;

    [IcicleField(Min = 0.01, Max = 2)]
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
