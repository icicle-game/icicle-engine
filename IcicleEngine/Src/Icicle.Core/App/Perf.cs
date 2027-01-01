namespace Icicle.Core;

/// <summary>Execution span of a System or Slice batch within a Schedule iteration.</summary>
public sealed record StepProfileSpan(
    string Schedule,
    int Iteration,
    string System,
    int Position,
    string Thread,
    double StartMs,
    double EndMs);

/// <summary>Per-Schedule timing and conflict-DAG critical path summary for one Step.</summary>
public sealed record ScheduleProfile(
    string Schedule,
    double WallMs,
    double WorkMs,
    double Concurrency,
    double CriticalPathMs,
    IReadOnlyList<string> CriticalPath);

/// <summary>Complete profiling snapshot of the most recent completed Step.</summary>
public sealed record StepProfile(
    IReadOnlyList<StepProfileSpan> Spans,
    IReadOnlyList<ScheduleProfile> Schedules)
{
    public static StepProfile Empty { get; } = new([], []);
}

/// <summary>One retained historical Step Profile entry (last 300 Steps).</summary>
public sealed record StepProfileEntry(
    long Step,
    uint Frame,
    double StartMs,
    double WallMs,
    IReadOnlyList<ScheduleProfile> Schedules,
    IReadOnlyList<StepProfileSpan> Spans);

/// <summary>Monotonic Step counter (starts at -1 before first Step; Edit Mode Steps counted too). One that is made again keeps its number.</summary>
public sealed class StepNumber
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<StepNumber>("icicle.StepNumber", state: false);

    public long Value { get; set; } = -1;

    /// <summary>How the Step that runs now is made. Between two of them there is nothing special about it.</summary>
    internal StepPlan Plan { get; set; }

    /// <summary>Whether what runs now is no Step: the App only draws again.</summary>
    internal bool IsRedraw { get; set; }

    /// <summary>
    /// The real seconds since the last picture, where the Driver knows them: a Step of an App that is edited takes none of the game, and a picture of
    /// a game that waits for others has no Step.
    /// </summary>
    internal double? Elapsed { private get; set; }

    /// <summary>The real seconds since the last picture, for what has to do with the screen and not with the game; 0 when nobody knows them.</summary>
    internal double SincePicture => Elapsed ?? Plan.Dt;
}

/// <summary>Deterministic performance counter readable on a World/App.</summary>
public sealed class PerfCounter(string id, Func<World, double> read) : IDefinedEntry
{
    public static RegistryKind<PerfCounter> Kind { get; } = new(
        "icicle.perf_counter",
        [Verb.Add, Verb.Replace, Verb.Disable]);

    public string Id { get; } = id;
    IRegistryKind IDefinedEntry.Kind => Kind;

    public double Read(World world) => read(world);

    public void Apply(IAppBuilder app) => app.Add(Kind, this);
}

public static class CorePerfCounters
{
    /// <summary>Total number of live Entities in the World.</summary>
    public static PerfCounter EntityCount { get; } = new(
        "icicle.entities",
        static world => world.AliveEntityCount);
}
