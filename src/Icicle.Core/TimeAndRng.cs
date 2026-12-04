using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>Core built-in ECS Resource definitions.</summary>
public static class CoreResources
{
    /// <summary>Frame delta (s), cumulative elapsed time (s), and completed Play Step count.</summary>
    public static ResourceDefinition Time { get; } = ResourceDefinition.Define(
        "icicle.Time",
        ComponentSchema.Create(
            ("dt", FieldSchema.F32),
            ("elapsed", FieldSchema.F32),
            ("frame", FieldSchema.U32)),
        state: true);

    /// <summary>Fixed-update timestep configuration and carry-over accumulator.</summary>
    public static ResourceDefinition FixedTime { get; } = ResourceDefinition.Define(
        "icicle.FixedTime",
        ComponentSchema.Create(
            ("step", FieldSchema.F32),
            ("accumulator", FieldSchema.F32),
            ("maxSteps", FieldSchema.U32)),
        state: true);

    /// <summary>Seeded deterministic PRNG state (mulberry32).</summary>
    public static ResourceDefinition Rng { get; } = ResourceDefinition.Define(
        "icicle.Rng",
        ComponentSchema.Create(("state", FieldSchema.U32)),
        state: true);

    public static ResourceDefinition StepNumber => Core.StepNumber.Resource;
    public static ResourceDefinition Assets => AssetStore.Resource;
    public static ResourceDefinition ScreenMessages => ScreenState.Resource;
    public static ResourceDefinition Storage => StoragePlugin.Resource;
    public static ResourceDefinition InputFrame => HostInputPlugin.InputFrame;
    public static ResourceDefinition InputActions => InputPlugin.InputActions;
    public static ResourceDefinition InputState => InputPlugin.InputState;
    public static ResourceDefinition FramePacing { get; } =
        ResourceDefinition.DefineObject<IFramePacing>("icicle.FramePacing", state: false);
    public static ResourceDefinition RedrawRequest { get; } =
        ResourceDefinition.DefineObject<IRedrawRequest>("icicle.RedrawRequest", state: false);
}

/// <summary>Deterministic mulberry32 PRNG (2^32 period) returning values in [0, 1).</summary>
public static class Mulberry32
{
    // shortcut: mulberry32 has a 2^32 period; switch to a larger-state generator if games need more.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double NextDouble(ref uint state)
    {
        unchecked
        {
            state += 0x6d2b79f5u;
            var t = state;
            t = (t ^ (t >> 15)) * (t | 1u);
            t ^= t + ((t ^ (t >> 7)) * (t | 61u));
            return (t ^ (t >> 14)) / 4294967296.0;
        }
    }

    public static double NextDouble(World world)
    {
        var words = world.GetResourceWords(CoreResources.Rng);
        var state = words[0];
        var value = NextDouble(ref state);
        words[0] = state;
        return value;
    }
}
