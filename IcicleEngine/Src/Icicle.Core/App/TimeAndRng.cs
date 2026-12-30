using System.Numerics;
using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>Per-App game time controls. Changes take effect at the next Step boundary.</summary>
public sealed class GameClock : IResource<GameClock>
{
    static ResourceDefinition<GameClock> IResource<GameClock>.Definition => CoreResources.Clock;

    private double _scale = 1;
    public double Scale
    {
        get => _scale;
        set
        {
            if (!double.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _scale = value;
        }
    }

    public bool Paused { get; set; }
    public bool Stopped { get; private set; }
    public double UnscaledDelta { get; private set; }
    public double UnscaledElapsed { get; private set; }

    internal double Advance(double delta)
    {
        var stopped = Paused || Scale == 0;
        var scaled = stopped ? 0 : delta * Scale;
        if (scaled > float.MaxValue) throw new ArgumentOutOfRangeException(nameof(delta));
        UnscaledDelta = delta;
        UnscaledElapsed += delta;
        Stopped = stopped;
        return scaled;
    }
}

/// <summary>The value of <c>icicle.Time</c>: the delta of the running schedule and the elapsed time, in seconds, and how many Play Steps have ended.</summary>
public readonly record struct TimeData(float Dt, float Elapsed, uint Frame) : IResource<TimeData>
{
    static ResourceDefinition<TimeData> IResource<TimeData>.Definition => CoreResources.Time;
}

/// <summary>The value of <c>icicle.FixedTime</c>: the timestep and what is left over for the next Step, in seconds, and the most FixedUpdate runs in one Step.</summary>
public readonly record struct FixedTimeData(float Step, float Accumulator, uint MaxSteps) : IResource<FixedTimeData>
{
    static ResourceDefinition<FixedTimeData> IResource<FixedTimeData>.Definition => CoreResources.FixedTime;
}

/// <summary>Core built-in ECS Resource definitions.</summary>
public static class CoreResources
{
    /// <summary>Frame delta (s), cumulative elapsed time (s), and completed Play Step count.</summary>
    public static ResourceDefinition<TimeData> Time { get; } = ResourceDefinition.Define<TimeData>(
        "icicle.Time",
        ComponentSchema.Create(
            ("dt", FieldSchema.F32),
            ("elapsed", FieldSchema.F32),
            ("frame", FieldSchema.U32)),
        state: true);

    /// <summary>Fixed-update timestep configuration and carry-over accumulator.</summary>
    public static ResourceDefinition<FixedTimeData> FixedTime { get; } = ResourceDefinition.Define<FixedTimeData>(
        "icicle.FixedTime",
        ComponentSchema.Create(
            ("step", FieldSchema.F32),
            ("accumulator", FieldSchema.F32),
            ("maxSteps", FieldSchema.U32)),
        state: true);

    /// <summary>Seeded deterministic PRNG state (<c>state</c> holds the configured u32 seed; <c>s</c> holds 256-bit Xoshiro256** lanes).</summary>
    public static ResourceDefinition Rng { get; } = ResourceDefinition.Define(
        "icicle.Rng",
        ComponentSchema.Create(
            ("state", FieldSchema.U32),
            ("s", FieldSchema.Array(FieldSchema.U32, 8))),
        state: true);

    public static ResourceDefinition<GameClock> Clock { get; } = ResourceDefinition.DefineObject<GameClock>("icicle.GameClock", state: false);
    public static ResourceDefinition StepNumber => Core.StepNumber.Resource;
    public static ResourceDefinition<AssetStore> Assets => AssetStore.Resource;
    public static ResourceDefinition<ScreenState> ScreenMessages => ScreenState.Resource;
    public static ResourceDefinition<HostStorage> Storage => StoragePlugin.Resource;
    public static ResourceDefinition InputFrame => HostInputPlugin.InputFrame;
    public static ResourceDefinition InputActions => InputPlugin.InputActions;
    public static ResourceDefinition InputState => InputPlugin.InputState;
    public static ResourceDefinition FramePacing { get; } =
        ResourceDefinition.DefineObject<IFramePacing>("icicle.FramePacing", state: false);
    public static ResourceDefinition RedrawRequest { get; } =
        ResourceDefinition.DefineObject<IRedrawRequest>("icicle.RedrawRequest", state: false);
}

/// <summary>Deterministic 64-bit Xoshiro256** PRNG (2^256 - 1 period) seeded via SplitMix64.</summary>
public static class Xoshiro256StarStar
{
    public struct State : IEquatable<State>
    {
        public ulong S0;
        public ulong S1;
        public ulong S2;
        public ulong S3;

        public readonly bool IsZero => (S0 | S1 | S2 | S3) == 0UL;

        public readonly bool Equals(State other) =>
            S0 == other.S0 && S1 == other.S1 && S2 == other.S2 && S3 == other.S3;

        public override readonly bool Equals(object? obj) => obj is State other && Equals(other);
        public override readonly int GetHashCode() => HashCode.Combine(S0, S1, S2, S3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong SplitMix64(ref ulong state)
    {
        unchecked
        {
            var z = state += 0x9E37_79B9_7F4A_7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
            return z ^ (z >> 31);
        }
    }

    public static State Seed(ulong seed)
    {
        var sm = seed;
        return new State
        {
            S0 = SplitMix64(ref sm),
            S1 = SplitMix64(ref sm),
            S2 = SplitMix64(ref sm),
            S3 = SplitMix64(ref sm),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong NextUInt64(ref State s)
    {
        unchecked
        {
            var result = BitOperations.RotateLeft(s.S1 * 5UL, 7) * 9UL;
            var t = s.S1 << 17;
            s.S2 ^= s.S0;
            s.S3 ^= s.S1;
            s.S1 ^= s.S2;
            s.S0 ^= s.S3;
            s.S2 ^= t;
            s.S3 = BitOperations.RotateLeft(s.S3, 45);
            return result;
        }
    }

    /// <summary>Returns a 53-bit uniform IEEE-754 double in [0, 1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double NextDouble(ref State s) =>
        (NextUInt64(ref s) >> 11) * (1.0 / (1UL << 53));

    public static void SeedWorld(World world, uint seed)
    {
        var words = world.GetResourceWords(CoreResources.Rng);
        words[0] = seed;
        WriteState(words.Slice(1, 8), Seed(seed));
    }

    public static ulong NextUInt64(World world)
    {
        var words = world.GetResourceWords(CoreResources.Rng);
        var state = ReadState(words.Slice(1, 8));
        if (state.IsZero) state = Seed(words[0]);
        var value = NextUInt64(ref state);
        WriteState(words.Slice(1, 8), state);
        return value;
    }

    public static double NextDouble(World world) =>
        (NextUInt64(world) >> 11) * (1.0 / (1UL << 53));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static State ReadState(ReadOnlySpan<uint> w) => new()
    {
        S0 = w[0] | ((ulong)w[1] << 32),
        S1 = w[2] | ((ulong)w[3] << 32),
        S2 = w[4] | ((ulong)w[5] << 32),
        S3 = w[6] | ((ulong)w[7] << 32),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteState(Span<uint> w, in State s)
    {
        w[0] = (uint)(s.S0 & 0xFFFF_FFFFUL);
        w[1] = (uint)(s.S0 >> 32);
        w[2] = (uint)(s.S1 & 0xFFFF_FFFFUL);
        w[3] = (uint)(s.S1 >> 32);
        w[4] = (uint)(s.S2 & 0xFFFF_FFFFUL);
        w[5] = (uint)(s.S2 >> 32);
        w[6] = (uint)(s.S3 & 0xFFFF_FFFFUL);
        w[7] = (uint)(s.S3 >> 32);
    }
}

/// <summary>Compatibility 32-bit PRNG wrapper; <see cref="NextDouble(World)"/> draws from <see cref="Xoshiro256StarStar"/>.</summary>
public static class Mulberry32
{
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

    public static double NextDouble(World world) => Xoshiro256StarStar.NextDouble(world);
}
