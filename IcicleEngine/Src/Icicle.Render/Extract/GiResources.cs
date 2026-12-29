using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Gi;

namespace Icicle.Render.Extract;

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

/// <summary>Scene-serializable <c>icicle.GlobalIllumination</c> resource settings.</summary>
public static class GiResources
{
    public static ResourceDefinition GlobalIllumination { get; } = ResourceDefinition.Define(
        "icicle.GlobalIllumination",
        ComponentSchema.Create(
            ("enabled", FieldSchema.Bool.Default(false)),
            ("preset", FieldSchema.EnumOf("medium", "test", "low", "high")),
            ("giIntensity", FieldSchema.F32.Default(1f).Bounds(0, 16)),
            ("hysteresis", FieldSchema.F32.Default(0.98f).Bounds(0, 0.99)),
            ("normalBias", FieldSchema.F32.Default(0.2f).Bounds(0, 2)),
            ("viewBias", FieldSchema.F32.Default(0.1f).Bounds(0, 2)),
            ("bounceIntensity", FieldSchema.F32.Default(1f).Bounds(0, 2)),
            ("relocationEnabled", FieldSchema.Bool.Default(true)),
            ("cascadeRadii", FieldSchema.Vec4f.Default(new[] { 0f, 0f, 0f, 0f })),
            ("debugProbeRadius", FieldSchema.F32.Default(0.15f).Bounds(0.01, 2))));

    internal static ConsoleOverrides Console { get; } = new(GlobalIllumination, static field => $"gi.{field}");

    /// <summary>The settings to draw with: those of the Scene under what the Dev Console set.</summary>
    internal static Dictionary<string, object?> Read(World world)
    {
        var words = world.GetResourceWords(GlobalIllumination);
        return GlobalIllumination.Schema.ReadRecord(
            world.FindObjectResource<ConsoleValues>(ConsoleValues.Resource) is { } values ? Console.Over(values, words) : words, 0);
    }

    internal static bool ReadBool(IReadOnlyDictionary<string, object?> rec, string key, bool fallback)
    {
        if (!rec.TryGetValue(key, out var raw) || raw is null) return fallback;
        return raw switch
        {
            bool b => b,
            uint u => u != 0u,
            int i => i != 0,
            _ => fallback,
        };
    }

    internal static float ReadFloat(IReadOnlyDictionary<string, object?> rec, string key, float fallback)
    {
        if (!rec.TryGetValue(key, out var raw) || raw is null) return fallback;
        return raw switch
        {
            float f => f,
            double d => (float)d,
            int i => i,
            uint u => u,
            _ => fallback,
        };
    }
}
