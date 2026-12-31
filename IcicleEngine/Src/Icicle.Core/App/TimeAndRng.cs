using System.Numerics;
using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>Per-App game time controls. Changes take effect at the next Step boundary.</summary>
public sealed class GameClock : IResource<GameClock>, IGoesBack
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

    /// <summary>
    /// Holds the game still from the next Step on: FixedUpdate and Update do not run, PostUpdate and Last run only Systems with
    /// <see cref="EditPolicy.Run"/>, and First, Extract and Render go on, so that input and menus work.
    /// </summary>
    public bool Paused { get; set; }
    public bool Stopped { get; private set; }
    /// <summary>
    /// Real seconds that the last Step took, whatever <see cref="Paused"/> and <see cref="Scale"/> say: for menus that move while
    /// the game is paused.
    /// </summary>
    public double UnscaledDelta { get; private set; }
    /// <summary>Real seconds since the start, pauses included.</summary>
    public double UnscaledElapsed { get; private set; }

    object IGoesBack.Capture() => (Scale, Paused, Stopped, UnscaledDelta, UnscaledElapsed);

    void IGoesBack.GoBack(object image) => (_scale, Paused, Stopped, UnscaledDelta, UnscaledElapsed) = ((double, bool, bool, double, double))image;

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
/// <param name="Dt">Seconds that the running Schedule moves the game on: the time since the last Step times
/// <see cref="GameClock.Scale"/>, or the fixed timestep in FixedUpdate.</param>
/// <param name="Elapsed">Seconds the game has run, without pauses.</param>
/// <param name="Frame">How many Steps the game has run: 0 in the first.</param>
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
            ("dt", FieldSchema.F32.Describe(ComponentSchema.KeepsDescriptions ? "Seconds that the running Schedule moves the game on: the time since the last Step, or the fixed timestep in FixedUpdate." : null)),
            ("elapsed", FieldSchema.F32.Describe(ComponentSchema.KeepsDescriptions ? "Seconds the game has run, without pauses." : null)),
            ("frame", FieldSchema.U32.Describe(ComponentSchema.KeepsDescriptions ? "How many Steps the game has run." : null)))
            .Describe(ComponentSchema.KeepsDescriptions ? "The clock of the game. The engine writes it." : null),
        state: true);

    /// <summary>Fixed-update timestep configuration and carry-over accumulator.</summary>
    public static ResourceDefinition<FixedTimeData> FixedTime { get; } = ResourceDefinition.Define<FixedTimeData>(
        "icicle.FixedTime",
        ComponentSchema.Create(
            ("step", FieldSchema.F32.Describe(ComponentSchema.KeepsDescriptions ? "Seconds of one FixedUpdate. 0 switches FixedUpdate off." : null)),
            ("accumulator", FieldSchema.F32.Describe(ComponentSchema.KeepsDescriptions ? "Seconds that wait for the next FixedUpdate. The engine writes it." : null)),
            ("maxSteps", FieldSchema.U32.Describe(ComponentSchema.KeepsDescriptions ? "The most FixedUpdates in one Step. Time beyond that is dropped, so a slow machine does not fall further and further behind." : null)))
            .Describe(ComponentSchema.KeepsDescriptions ? "How often FixedUpdate runs, in which physics and characters move." : null),
        state: true);

    /// <summary>Seeded deterministic PRNG state (<c>state</c> holds the configured u32 seed; <c>s</c> holds 256-bit Xoshiro256** lanes).</summary>
    public static ResourceDefinition Rng { get; } = ResourceDefinition.Define(
        "icicle.Rng",
        ComponentSchema.Create(
            ("state", FieldSchema.U32.Describe(ComponentSchema.KeepsDescriptions ? "The seed the game was started with." : null)),
            ("s", FieldSchema.Array(FieldSchema.U32, 8).Describe(ComponentSchema.KeepsDescriptions ? "Where the sequence of random numbers is." : null)))
            .Describe(ComponentSchema.KeepsDescriptions ? "The random numbers of the game: the same seed gives the same ones." : null),
        state: true);

    public static ResourceDefinition<GameClock> Clock { get; } = ResourceDefinition.DefineObject<GameClock>("icicle.GameClock", state: false);
    public static ResourceDefinition StepNumber => Core.StepNumber.Resource;
    public static ResourceDefinition<AssetStore> Assets => AssetStore.Resource;
    public static ResourceDefinition<ScreenState> ScreenMessages => ScreenState.Resource;
    /// <summary>Where the game keeps saves and settings between runs; on a Host without storage it is lost when the game ends.</summary>
    public static ResourceDefinition<HostStorage> Storage => StoragePlugin.Resource;
    public static ResourceDefinition InputFrame => HostInputPlugin.InputFrame;
    public static ResourceDefinition InputActions => InputPlugin.InputActions;
    public static ResourceDefinition InputState => InputPlugin.InputState;
    public static ResourceDefinition FramePacing { get; } =
        ResourceDefinition.DefineObject<IFramePacing>("icicle.FramePacing", state: false);
    public static ResourceDefinition StepSource { get; } =
        ResourceDefinition.DefineObject<IStepSource>("icicle.StepSource", state: false);
    public static ResourceDefinition RedrawRequest { get; } =
        ResourceDefinition.DefineObject<IRedrawRequest>("icicle.RedrawRequest", state: false);
}

/// <summary>
/// The random numbers of the game, as a parameter of a System. The seed that the game starts with decides them, so a recording plays
/// the same way again. Systems that take it run one after the other.
/// </summary>
public readonly struct Rng : ISystemParam<Rng>
{
    private readonly World _world;

    private Rng(World world) => _world = world;

    /// <summary>A number from 0 up to 1, and never 1 itself.</summary>
    public float Next() => (Xoshiro256StarStar.NextUInt64(_world) >> 40) * (1f / (1 << 24));

    /// <summary>A number from <paramref name="min"/> up to <paramref name="max"/>, and never <paramref name="max"/> itself when it is the greater one.</summary>
    public float Range(float min, float max)
    {
        var value = min + (max - min) * Next();
        // The sum is rounded, which can reach max although Next never reaches 1.
        return min < max ? MathF.Min(value, MathF.BitDecrement(max)) : value;
    }

    static SystemParam? ISystemParam<Rng>.Declare() => SystemParam.ResMut(CoreResources.Rng);
    static Rng ISystemParam<Rng>.Bind(SystemContext context, string name) => new(context.UndeclaredWorld);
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

/// <summary>Small random number sequences of your own, apart from <see cref="CoreResources.Rng"/>.</summary>
public static class Mulberry32
{
    /// <summary>
    /// The next random number from 0 up to but not including 1; <paramref name="state"/> starts as any seed and moves on, and the
    /// same seed gives the same numbers.
    /// </summary>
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
}
