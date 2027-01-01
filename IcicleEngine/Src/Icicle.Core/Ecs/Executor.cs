using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;

namespace Icicle.Core;

public interface IExecutor : IDisposable
{
    string Kind { get; }
    void Run(string schedule);
    Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class ExecutorContext(World world, Func<StepProfile> profile, Func<string, IScheduleRun> begin)
{
    public World World { get; } = world;
    public StepProfile Profile => profile();
    public IScheduleRun Begin(string schedule) => begin(schedule);
}

public interface IScheduleRun
{
    string Schedule { get; }
    IReadOnlyList<ISystemRun> Systems { get; }
    void End();
}

public interface ISystemRun
{
    string Id { get; }
    int Position { get; }
    SystemAccess Access { get; }
    bool Sliced { get; }
    IReadOnlyList<int> After { get; }
    int Start();
    void RunSlices(int from, int to);
    void Finish();
    void Run();
}

public sealed record ScheduleRunOptions(
    bool EditMode,
    EngineLog Log,
    ScreenState Screen,
    Func<double?>? Now,
    Func<Dictionary<string, double>> SystemMs,
    Func<string> ExecutorKind);

public sealed class ScheduleRecording(List<StepProfileSpan> spans, int iteration)
{
    public List<StepProfileSpan> Spans { get; } = spans;
    public int Iteration { get; set; } = iteration;
    public double WorkMs { get; set; }
    public double CriticalPathMs { get; set; }
    public List<string> CriticalPath { get; } = [];
}

internal readonly record struct BufferedLogEntry(
    byte Kind, // 0 = log, 1 = print, 2 = clear
    LogLevel Level,
    string Text,
    JsonNode? Data,
    ScreenLine Line = default);

internal sealed class SliceOutput
{
    public List<Commands> Commands { get; } = [];
    public List<(MessageDefinition Message, uint[] Words)> Messages { get; } = [];
    public List<BufferedLogEntry> Logs { get; } = [];
    public List<string> IteratedReaders { get; } = [];

    public void Clear()
    {
        Commands.Clear();
        Messages.Clear();
        Logs.Clear();
        IteratedReaders.Clear();
    }
}

internal static class ExecutorPools
{
    private const int MaxPooled = 256;
    private static readonly ConcurrentBag<SliceOutput> Outputs = [];
    private static readonly ConcurrentBag<Commands> CommandBuffers = [];
    private static readonly ConcurrentBag<List<BufferedLogEntry>> LogLists = [];

    public static SliceOutput RentOutput() => Outputs.TryTake(out var o) ? o : new SliceOutput();

    public static void ReturnOutput(SliceOutput output)
    {
        output.Clear();
        if (Outputs.Count < MaxPooled) Outputs.Add(output);
    }

    public static Commands RentCommands(uint tick)
    {
        if (!CommandBuffers.TryTake(out var c)) c = new Commands();
        c.Scope = tick;
        return c;
    }

    public static void ReturnCommands(Commands cmd)
    {
        cmd.Clear();
        if (CommandBuffers.Count < MaxPooled) CommandBuffers.Add(cmd);
    }

    public static List<BufferedLogEntry> RentLogList() => LogLists.TryTake(out var l) ? l : [];

    public static void ReturnLogList(List<BufferedLogEntry> list)
    {
        list.Clear();
        if (LogLists.Count < MaxPooled) LogLists.Add(list);
    }
}

internal sealed class BufferedLogger(List<BufferedLogEntry> target) : SystemLogger
{
    public List<BufferedLogEntry> Target = target;
    public override void Debug(string message, JsonNode? data = null) => Target.Add(new(0, LogLevel.Debug, message, data));
    public override void Info(string message, JsonNode? data = null) => Target.Add(new(0, LogLevel.Info, message, data));
    public override void Warn(string message, JsonNode? data = null) => Target.Add(new(0, LogLevel.Warn, message, data));
    public override void Error(string message, JsonNode? data = null) => Target.Add(new(0, LogLevel.Error, message, data));
}

internal sealed class BufferedScreen(List<BufferedLogEntry> target) : ScreenPrinter
{
    public List<BufferedLogEntry> Target = target;
    public override void Print(string text, string? key = null, double? seconds = ScreenState.DefaultDuration, ScreenColor? color = null, string? window = null) =>
        Target.Add(new(1, default, text, null, new(key, seconds, color, window)));
    public override void Clear(string? key = null) => Target.Add(new(2, default, string.Empty, null, new(key, null, null, null)));
}

/// <summary>Immutable precomputed DAG adjacency and in-degree tables for a Schedule Run.</summary>
internal sealed class SchedulePlan
{
    public readonly int Count;
    public readonly int[] InDegree;
    public readonly int[][] Next;
    public readonly int[] InitialReady;

    public SchedulePlan(List<ScheduleRuns.SystemRunState> systems, bool edit)
    {
        Count = systems.Count;
        InDegree = new int[Count];
        var adj = new List<int>[Count];
        for (var i = 0; i < Count; i++) adj[i] = [];
        var ready = new List<int>();
        for (var i = 0; i < Count; i++)
        {
            if (edit) systems[i].IndexEdit = i;
            else systems[i].IndexAll = i;
            var after = edit ? systems[i].AfterEdit : systems[i].AfterAll;
            InDegree[i] = after.Length;
            if (after.Length == 0) ready.Add(i);
            foreach (var dep in after) adj[dep].Add(i);
        }
        Next = new int[Count][];
        for (var i = 0; i < Count; i++) Next[i] = adj[i].Count == 0 ? [] : [.. adj[i]];
        InitialReady = ready.Count == 0 ? [] : [.. ready];
    }
}

/// <summary>Manages Schedule Run state, Sync Points, tick clamping, and deterministic merging of slice outputs.</summary>
public sealed class ScheduleRuns
{
    private const uint ClampEvery = 1u << 28;

    private readonly Dictionary<string, ScheduleState> _schedules = new(StringComparer.Ordinal);
    private readonly ScheduleRunOptions _options;
    private ScheduleState? _active;
    internal Action? SettleWorkers { get; set; }

    public ScheduleRuns(World world, IReadOnlyList<FrozenSchedule> schedules, ScheduleRunOptions options)
    {
        _options = options;
        foreach (var fs in schedules)
        {
            var state = new ScheduleState(fs.Id, world, options);
            for (var pos = 0; pos < fs.Systems.Count; pos++)
            {
                var sys = fs.Systems[pos];
                if (!sys.Enabled || (options.EditMode && sys.Edit != EditPolicy.Run)) continue;
                var run = new SystemRunState(state, sys.Entry.Value, pos, sys.Access, sys.Edit == EditPolicy.Run);
                state.All.Add(run);
                if (run.EditRuns) state.Edit.Add(run);
            }
            state.BuildPlans();
            _schedules[fs.Id] = state;
        }
    }

    /// <summary>Has the Steps go by <paramref name="retakes"/>, for a game that goes back.</summary>
    internal void Join(Retakes retakes)
    {
        _retakes = retakes;
        foreach (var state in _schedules.Values)
        {
            state.Retakes = retakes;
            foreach (var run in state.All) run.IsLocal = state.Schedule is CoreSchedules.Extract or CoreSchedules.Render || run.System.IsLocal;
        }
    }

    private Retakes? _retakes;

    /// <summary>Notes that the Step has been made to its end after all.</summary>
    internal void MissNone()
    {
        foreach (var run in Systems) run.HasMissed = false;
    }

    /// <summary>Notes that a Step whose guess failed did not come to this Schedule.</summary>
    internal void Miss(string schedule)
    {
        foreach (var run in _schedules[schedule].All) run.HasMissed |= run.IsLocal;
    }

    /// <summary>Tells the Systems of this machine alone which Entity has got or lost a Component since they ran.</summary>
    /// <param name="all">Whether also those that did not come to their turn in the last Step.</param>
    internal void Tell(ComponentDefinition component, bool isAdded, Entity entity, bool all)
    {
        foreach (var run in Systems) if (run.IsLocal && (all || !run.HasMissed)) run.Tell(component, isAdded, entity);
    }

    /// <summary>Gives a Message to the Systems of this machine alone: what it tells is not so for the other players.</summary>
    internal void Send(MessageDefinition message, ReadOnlySpan<uint> words)
    {
        foreach (var run in Systems)
        {
            if (!run.IsLocal) continue;
            foreach (var reader in run.Readers) if (ReferenceEquals(reader.Message, message)) reader.AddLate(words);
        }
    }

    /// <summary>Has the Systems of this machine alone look at what differed in the comparison with this number when they run next.</summary>
    /// <param name="all"><inheritdoc cref="Tell" path="/param[@name='all']"/></param>
    internal void Look(int comparison, bool all)
    {
        foreach (var run in Systems) if (run.IsLocal && (all || !run.HasMissed)) run.Look(comparison);
    }

    /// <summary>The System that wrote what has <paramref name="tick"/> for its change tick, when it did so in the last Step; null for what Commands wrote.</summary>
    internal string? WriterAt(uint tick) => _schedules.Values.SelectMany(static state => state.All).FirstOrDefault(run => run.Tick == tick)?.Id;

    public IScheduleRun Begin(string schedule)
    {
        if (_active is null)
            throw new InvalidOperationException($"Executor \"{_options.ExecutorKind()}\" began Schedule \"{schedule}\" outside a Step.");
        if (!string.Equals(_active.Schedule, schedule, StringComparison.Ordinal))
            throw new InvalidOperationException($"Executor \"{_options.ExecutorKind()}\" began Schedule \"{schedule}\" while asked to run \"{_active.Schedule}\".");
        if (_active.Ended)
            throw new InvalidOperationException($"Executor \"{_options.ExecutorKind()}\" began another Schedule Run of \"{schedule}\" after ending it.");
        if (_active.Began)
            throw new InvalidOperationException($"Executor \"{_options.ExecutorKind()}\" began Schedule \"{schedule}\" twice without ending it.");
        _active.Began = true;
        return _active.Open();
    }

    public void Run(IExecutor executor, string schedule, ScheduleRecording? recording = null, bool editOnly = false)
    {
        if (!_schedules.TryGetValue(schedule, out var state))
            throw new KeyNotFoundException($"No Schedule is named \"{schedule}\".");

        _active = state;
        state.Recording = recording;
        state.EditOnly = editOnly;
        try
        {
            executor.Run(schedule);
            if (!state.Ended)
            {
                throw new InvalidOperationException(
                    $"Executor \"{executor.Kind}\" returned from running Schedule \"{schedule}\" without beginning and ending exactly one run.");
            }
        }
        catch
        {
            SettleWorkers?.Invoke();
            if (state.Began) state.Abort();
            throw;
        }
        finally
        {
            _active = null;
            state.Began = false;
            state.Ended = false;
            state.Recording = null;
        }
        if (recording is not null) state.RecordCriticalPath(recording);
    }

    /// <summary>For every Query of every System when it last ran, and for every reader how far it has read, for <see cref="Put"/>.</summary>
    internal sealed record Image((bool HasRun, uint Tick, uint? LastRun)[] Queries, long[] Readers);

    private IEnumerable<SystemRunState> Systems => _schedules.Values.SelectMany(static schedule => schedule.All);

    private (Query[] Queries, MessageReader[] Readers)? _all;
    private (Query[] Queries, MessageReader[] Readers) All => _all ??=
        ([.. Systems.SelectMany(static system => system.Queries)], [.. Systems.SelectMany(static system => system.Readers)]);

    internal Image Capture() => new(Array.ConvertAll(All.Queries, static query => query.Runs), Array.ConvertAll(All.Readers, static reader => reader.Cursor));

    internal void Put(Image image)
    {
        for (var i = 0; i < All.Queries.Length; i++) All.Queries[i].Runs = image.Queries[i];
        for (var i = 0; i < All.Readers.Length; i++) All.Readers[i].Cursor = image.Readers[i];
    }

    /// <summary>The Systems of <paramref name="schedules"/> run next as if for the first time: whatever is there counts as changed.</summary>
    internal void StartOver(params ReadOnlySpan<string> schedules)
    {
        foreach (var id in schedules)
        {
            foreach (var run in _schedules[id].All) run.StartOver();
        }
    }

    internal sealed class SystemRunState : ISystemRun
    {
        internal enum RunPhase { Ready, Started, Finished }

        private readonly Dictionary<string, Query> _queries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ResourceDefinition> _resources = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _resourceWritable = new(StringComparer.Ordinal);
        private readonly Dictionary<string, MessageReader> _readers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, MessageDefinition> _writers = new(StringComparer.Ordinal);
        private readonly List<string> _commandParams = [];
        private readonly bool _hasLog;
        private readonly bool _hasScreen;
        private readonly bool _hasWorld;
        private readonly bool _hasHierarchy;
        private readonly Query? _slicedQuery;

        private sealed class WorkerContextState
        {
            public readonly Dictionary<string, Query> Queries;
            public readonly Query? SlicedQuery;
            public readonly Dictionary<string, MessageReader> Readers;
            public readonly Dictionary<string, MessageWriter> Writers;
            public readonly Dictionary<string, Commands> CommandsMap;
            public readonly BufferedLogger? Logger;
            public readonly BufferedScreen? Screen;
            public readonly SystemContext Context;
            public SliceOutput? CurrentOutput;

            public WorkerContextState(SystemRunState owner)
            {
                Queries = new Dictionary<string, Query>(owner._queries.Count, StringComparer.Ordinal);
                foreach (var (name, q) in owner._queries)
                    Queries[name] = q.Fork(owner.Tick, q.LastRun);
                SlicedQuery = owner.System.ParallelParam is not null ? Queries[owner.System.ParallelParam] : null;

                Readers = new Dictionary<string, MessageReader>(owner._readers.Count, StringComparer.Ordinal);
                foreach (var (name, _) in owner._readers)
                    Readers[name] = new MessageReader(owner.Owner.World.Messages, owner.System.Params[name].Message!);

                Writers = new Dictionary<string, MessageWriter>(owner._writers.Count, StringComparer.Ordinal);
                foreach (var (name, msg) in owner._writers)
                    Writers[name] = new MessageWriter((m, words) => CurrentOutput!.Messages.Add((m, words)), msg);

                CommandsMap = new Dictionary<string, Commands>(owner._commandParams.Count, StringComparer.Ordinal);
                Commands? placeholder = null;
                foreach (var name in owner._commandParams)
                {
                    var dummy = new Commands();
                    CommandsMap[name] = dummy;
                    placeholder ??= dummy;
                }

                var emptyLogs = new List<BufferedLogEntry>();
                Logger = owner._hasLog ? new BufferedLogger(emptyLogs) : null;
                Screen = owner._hasScreen ? new BufferedScreen(emptyLogs) : null;
                Context = new SystemContext(
                    owner.Owner.World, owner.Tick, Queries, owner._resources, owner._resourceWritable,
                    Readers, Writers, CommandsMap, placeholder, Logger, Screen, owner._hasWorld, owner._hasHierarchy, null, owner.Owner.Options.EditMode);
            }

            public void BindCommands(SystemRunState owner, SliceOutput output)
            {
                foreach (var name in owner._commandParams)
                {
                    var buf = ExecutorPools.RentCommands(owner.Tick);
                    CommandsMap[name] = buf;
                    output.Commands.Add(buf);
                }
            }
        }

        private readonly ConcurrentBag<WorkerContextState> _workerPool = [];
        private readonly Dictionary<string, MessageWriter> _appWriters;
        private readonly Dictionary<string, Commands> _appCommands;
        private readonly BufferedLogger? _appLogger;
        private readonly BufferedScreen? _appScreen;
        private readonly SystemContext? _reusableAppContext;

        internal readonly ScheduleState Owner;
        internal readonly SystemDefinition System;
        internal readonly bool EditRuns;
        internal readonly int[] AfterAll;
        internal readonly int[] AfterEdit;
        internal int IndexAll;
        internal int IndexEdit;

        internal uint Tick;
        internal int SliceCount;
        internal double StartedMs;
        internal double FirstSpan;
        internal double LastSpan;
        internal double PathMs;
        internal SystemRunState? Predecessor;
        internal RunPhase Phase;
        internal int NextSlice;
        internal bool DispatchedToWorkers;
        internal bool HandedBack;

        /// <summary>Whether only this machine has it: see <see cref="Retakes"/>.</summary>
        internal bool IsLocal;
        /// <summary>Whether it is local and has yet to run in a Step whose guess failed.</summary>
        internal bool HasMissed;
        /// <summary>Whether it is left out in this Step.</summary>
        internal bool IsLeftOut;
        private bool _wentBack;
        // Which Entities got or lost a Component since it ran, although it knows them otherwise.
        private Dictionary<(ComponentDefinition Component, Entity Entity), bool>? _told;
        internal int CoveredSlices;
        internal int InFlightTasks;
        internal SliceOutput?[]? WorkerOutputs;

        internal readonly List<Commands> PendingCommands = [];
        internal readonly List<List<BufferedLogEntry>> PendingLogs = [];

        public SystemRunState(
            ScheduleState owner,
            SystemDefinition system,
            int position,
            SystemAccess access,
            bool editRuns)
        {
            Owner = owner;
            System = system;
            Position = position;
            Access = access;
            EditRuns = editRuns;
            Id = system.Id;
            Sliced = system.ParallelParam is not null;

            AfterAll = BuildAfter(owner.All, access);
            AfterEdit = editRuns ? BuildAfter(owner.Edit, access) : [];

            foreach (var (name, p) in system.Params)
            {
                switch (p.Kind)
                {
                    case SystemParamKind.Query:
                        _queries[name] = owner.World.Query(p.QuerySpec!);
                        if (Sliced && name != system.ParallelParam && p.QuerySpec!.Terms.Any(static term => term.Access == QueryAccess.Write))
                            _queries[name].WrittenBesideSlices = Id;
                        break;
                    case SystemParamKind.Resource:
                        _resources[name] = p.Resource!;
                        _resourceWritable[name] = p.IsWrite;
                        break;
                    case SystemParamKind.Messages:
                        if (p.IsWrite) _writers[name] = p.Message!;
                        else _readers[name] = new MessageReader(owner.World.Messages, p.Message!);
                        break;
                    case SystemParamKind.Commands:
                        _commandParams.Add(name);
                        break;
                    case SystemParamKind.Log:
                        _hasLog = true;
                        break;
                    case SystemParamKind.Screen:
                        _hasScreen = true;
                        break;
                    case SystemParamKind.World:
                        _hasWorld = true;
                        break;
                    case SystemParamKind.Hierarchy:
                        _hasHierarchy = true;
                        break;
                }
            }
            if (system.ParallelParam is not null) _slicedQuery = _queries[system.ParallelParam];

            _appWriters = new Dictionary<string, MessageWriter>(_writers.Count, StringComparer.Ordinal);
            foreach (var (name, msg) in _writers)
                _appWriters[name] = new MessageWriter((m, words) => Owner.World.Messages.WriteWords(m, words), msg);

            _appCommands = new Dictionary<string, Commands>(_commandParams.Count, StringComparer.Ordinal);
            var dummyLogs = new List<BufferedLogEntry>();
            _appLogger = _hasLog ? new BufferedLogger(dummyLogs) : null;
            _appScreen = _hasScreen ? new BufferedScreen(dummyLogs) : null;
            if (_commandParams.Count == 0)
            {
                _reusableAppContext = new SystemContext(
                    Owner.World, 0u, _queries, _resources, _resourceWritable,
                    _readers, _appWriters, _appCommands, null, _appLogger, _appScreen, _hasWorld, _hasHierarchy, null, Owner.Options.EditMode);
            }
        }

        private static int[] BuildAfter(List<SystemRunState> prior, SystemAccess access)
        {
            var indices = new List<int>();
            for (var i = 0; i < prior.Count; i++)
            {
                if (prior[i].Access.ConflictsWith(access)) indices.Add(i);
            }
            return [.. indices];
        }

        public string Id { get; }
        public int Position { get; }
        public SystemAccess Access { get; }
        public bool Sliced { get; }
        public int ExpectedCount => Sliced ? SliceCount : 1;
        public int ActiveIndex => Owner.EditOnly ? IndexEdit : IndexAll;
        internal int[] After => Owner.EditOnly ? AfterEdit : AfterAll;
        IReadOnlyList<int> ISystemRun.After => After;

        internal IEnumerable<Query> Queries => _queries.Values;
        internal IEnumerable<MessageReader> Readers => _readers.Values;

        internal void StartOver()
        {
            foreach (var query in _queries.Values) query.StartOver();
        }

        public int Start()
        {
            Owner.AssertOpen();
            if (Phase != RunPhase.Ready)
                throw new InvalidOperationException($"Executor \"{Owner.Options.ExecutorKind()}\" started System \"{Id}\" twice.");
            var activeSystems = Owner.ActiveSystems;
            foreach (var idx in After)
            {
                var before = activeSystems[idx];
                if (before.Phase != RunPhase.Finished)
                {
                    throw new InvalidOperationException(
                        $"Executor \"{Owner.Options.ExecutorKind()}\" started System \"{Id}\" before conflicting System \"{before.Id}\" finished.");
                }
            }
            Phase = RunPhase.Started;
            Owner.World.Tick = Tick;
            if (Access.Exclusive) Owner.Sync();

            foreach (var q in _queries.Values)
            {
                q.Begin();
                q.SyncMatches();
            }
            foreach (var r in _readers.Values) r.BeginWindow();
            PendingCommands.Clear();
            PendingLogs.Clear();
            WorkerOutputs = null;
            if (Owner.Retakes is { } retakes && Prepare(retakes))
            {
                SliceCount = 0;
                NextSlice = ExpectedCount;
                return 0;
            }

            SliceCount = _slicedQuery is not null ? _slicedQuery.SliceCount(System.SlicePartitions ?? 1) : 0;
            if (Owner.Options.Now?.Invoke() is double nowMs) StartedMs = nowMs;
            return SliceCount;
        }

        /// <summary>Says whether the System is left out of this Step, and readies its readers.</summary>
        private bool Prepare(Retakes retakes)
        {
            // After a guess has failed the World is half-way. The input is still taken in, or it would be lost.
            var isLeftOut = retakes.HasFailed && !(IsLocal && Owner.Schedule == CoreSchedules.First);
            if (IsLocal && retakes.IsAgain) isLeftOut |= !(HasMissed && retakes.IsRest);
            else if (IsLocal && isLeftOut) HasMissed = true;
            IsLeftOut = isLeftOut;
            if (!IsLocal) return isLeftOut;
            foreach (var reader in _readers.Values)
            {
                if (reader.Message.Tracks is null) retakes.Sift(Id, reader);
                // The comparison with what it saw last tells better who came and went.
                else if (isLeftOut) reader.SkipWindow();
                else if (_told is { Count: > 0 }) ReadTold(reader, reader.Message.Tracks);
            }
            return isLeftOut;
        }

        internal void Look(int comparison)
        {
            _wentBack = true;
            foreach (var query in _queries.Values) if (query.SeenAt == 0) query.SeenAt = comparison;
        }

        internal void Tell(ComponentDefinition component, bool isAdded, Entity entity)
        {
            if (!_readers.Values.Any(reader => ReferenceEquals(reader.Message.Tracks, component))) return;
            // One that came and went meanwhile, or the other way round, is as it was.
            if (!(_told ??= []).Remove((component, entity))) _told[(component, entity)] = isAdded;
        }

        /// <summary>
        /// Makes a reader of Lifecycle Messages tell the way from what the System knows to what there is now. Entities that are made again
        /// have the numbers they had, so the Messages alone could say that one came twice.
        /// </summary>
        private void ReadTold(MessageReader reader, ComponentDefinition component)
        {
            var world = Owner.World;
            var isAdded = ReferenceEquals(reader.Message, LifecycleMessage.Added(component));
            foreach (var ((told, entity), came) in _told!)
            {
                if (ReferenceEquals(told, component) && came == isAdded && world.Has(entity, component) == came) reader.AddLate([(uint)(entity.Raw & 0xFFFF_FFFFUL), (uint)(entity.Raw >> 32)]);
            }
            for (var (at, to) = reader.Window; at < to; at++)
            {
                var words = world.Messages.WordsAt(reader.Message, at);
                if (!_told.ContainsKey((component, new Entity(words[0] | ((ulong)words[1] << 32))))) reader.AddLate(words);
            }
            reader.SkipWindow();
        }

        private void Body(SystemContext context, IReadOnlyList<QuerySlice>? slices)
        {
            context.WentBack = _wentBack;
            if (Owner.Retakes is not { } retakes) System.RunBody(context, slices);
            else if (IsLocal) Retakes.RunLocal(System, context, slices);
            else retakes.Try(System, context, slices);
        }

        private SystemContext BuildAppContext(QuerySlice? slice, SliceOutput output)
        {
            if (_slicedQuery is not null) _slicedQuery.Only = slice;
            if (_appLogger is not null) _appLogger.Target = output.Logs;
            if (_appScreen is not null) _appScreen.Target = output.Logs;
            if (_reusableAppContext is not null)
            {
                _reusableAppContext.Reset(Tick, slice);
                return _reusableAppContext;
            }
            _appCommands.Clear();
            Commands? firstCmd = null;
            foreach (var name in _commandParams)
            {
                var buf = ExecutorPools.RentCommands(Tick);
                _appCommands[name] = buf;
                output.Commands.Add(buf);
                firstCmd ??= buf;
            }
            return new SystemContext(
                Owner.World, Tick, _queries, _resources, _resourceWritable,
                _readers, _appWriters, _appCommands, firstCmd, _appLogger, _appScreen, _hasWorld, _hasHierarchy, slice, Owner.Options.EditMode);
        }

        private void CollectAppOutput(SliceOutput output)
        {
            foreach (var c in output.Commands)
            {
                if (!c.IsEmpty) PendingCommands.Add(c);
                else ExecutorPools.ReturnCommands(c);
            }
            if (output.Logs.Count > 0)
            {
                var copy = ExecutorPools.RentLogList();
                copy.AddRange(output.Logs);
                PendingLogs.Add(copy);
            }
            ExecutorPools.ReturnOutput(output);
        }

        /// <summary>Executes slice range [from, to) isolated from App-thread mutable state (safe on worker threads).</summary>
        internal SliceOutput?[] ExecuteIsolatedRange(int from, int to, SliceOutput?[] outputs)
        {
            var ws = _workerPool.TryTake(out var pooled) ? pooled : new WorkerContextState(this);
            try
            {
                foreach (var (name, q) in _queries)
                {
                    ws.Queries[name].ResetFork(q, Tick, q.LastRun);
                }
                foreach (var (name, r) in _readers)
                {
                    var (wf, wt) = r.Window;
                    ws.Readers[name].ResumeWindow(wf, wt);
                    ws.Readers[name].ShareLate(r);
                }

                SystemContext MakeWorkerContext(QuerySlice? slice, SliceOutput output)
                {
                    ws.CurrentOutput = output;
                    if (ws.SlicedQuery is not null) ws.SlicedQuery.Only = slice;
                    foreach (var r in ws.Readers.Values)
                    {
                        var (wf, wt) = r.Window;
                        r.ResumeWindow(wf, wt);
                    }
                    if (ws.Logger is not null) ws.Logger.Target = output.Logs;
                    if (ws.Screen is not null) ws.Screen.Target = output.Logs;
                    if (_commandParams.Count == 0)
                    {
                        ws.Context.Reset(Tick, slice);
                        return ws.Context;
                    }
                    ws.BindCommands(this, output);
                    return new SystemContext(
                        Owner.World, Tick, ws.Queries, _resources, _resourceWritable,
                        ws.Readers, ws.Writers, ws.CommandsMap, output.Commands[0], ws.Logger, ws.Screen, _hasWorld, _hasHierarchy, slice, Owner.Options.EditMode);
                }

                void RecordIterated(SliceOutput output)
                {
                    foreach (var (name, r) in ws.Readers)
                    {
                        if (r.WasIterated) output.IteratedReaders.Add(name);
                    }
                }

                if (!Sliced)
                {
                    var outSingle = ExecutorPools.RentOutput();
                    outputs[0] = outSingle;
                    Body(MakeWorkerContext(null, outSingle), null);
                    RecordIterated(outSingle);
                    return outputs;
                }

                var slices = _slicedQuery!.SlicesIn(from, to, System.SlicePartitions ?? 1);
                if (System.RunSlices is not null)
                {
                    var batchOut = ExecutorPools.RentOutput();
                    if (outputs.Length > 0) outputs[0] = batchOut;
                    Body(MakeWorkerContext(null, batchOut), slices);
                    RecordIterated(batchOut);
                    return outputs;
                }

                for (var i = 0; i < slices.Count; i++)
                {
                    var sliceOut = ExecutorPools.RentOutput();
                    outputs[i] = sliceOut;
                    Body(MakeWorkerContext(slices[i], sliceOut), null);
                    RecordIterated(sliceOut);
                }
                return outputs;
            }
            finally
            {
                ws.CurrentOutput = null;
                if (ws.SlicedQuery is not null) ws.SlicedQuery.Only = null;
                _workerPool.Add(ws);
            }
        }

        internal void MergeWorkerOutputs()
        {
            if (WorkerOutputs is not null)
            {
                for (var i = 0; i < WorkerOutputs.Length; i++)
                {
                    var output = WorkerOutputs[i];
                    if (output is null) continue;
                    foreach (var cmd in output.Commands)
                    {
                        if (!cmd.IsEmpty) PendingCommands.Add(cmd);
                        else ExecutorPools.ReturnCommands(cmd);
                    }
                    if (output.Logs.Count > 0)
                    {
                        var copy = ExecutorPools.RentLogList();
                        copy.AddRange(output.Logs);
                        PendingLogs.Add(copy);
                    }
                    foreach (var name in output.IteratedReaders)
                    {
                        if (_readers.TryGetValue(name, out var r)) r.MarkIteratedElsewhere();
                    }
                    foreach (var (m, words) in output.Messages)
                    {
                        Owner.World.Messages.WriteWords(m, words);
                    }
                    ExecutorPools.ReturnOutput(output);
                }
                WorkerOutputs = null;
            }
            NextSlice = ExpectedCount;
            HandedBack = true;
        }

        public void RunSlices(int from, int to)
        {
            Owner.AssertOpen();
            if (IsLeftOut) return;
            if (DispatchedToWorkers)
                throw new InvalidOperationException($"System \"{Id}\" was already dispatched to workers.");
            if (Phase != RunPhase.Started || from != NextSlice || to < from || to > SliceCount)
                throw new InvalidOperationException($"System \"{Id}\" slices [{from}, {to}) ran out of order.");

            NextSlice = Sliced ? to : 1;
            Owner.World.Tick = Tick;
            var clock = Owner.Recording is not null && (!Sliced || from < to) ? Owner.Options.Now : null;
            var startMs = clock?.Invoke();

            if (!Sliced)
            {
                var output = ExecutorPools.RentOutput();
                try
                {
                    Body(BuildAppContext(null, output), null);
                }
                finally
                {
                    CollectAppOutput(output);
                }
            }
            else if (from < to)
            {
                var mine = _slicedQuery!.SlicesIn(from, to, System.SlicePartitions ?? 1);
                if (System.RunSlices is not null)
                {
                    var output = ExecutorPools.RentOutput();
                    try
                    {
                        Body(BuildAppContext(null, output), mine);
                    }
                    finally
                    {
                        CollectAppOutput(output);
                    }
                }
                else
                {
                    for (var i = 0; i < mine.Count; i++)
                    {
                        var output = ExecutorPools.RentOutput();
                        try
                        {
                            Body(BuildAppContext(mine[i], output), null);
                        }
                        finally
                        {
                            CollectAppOutput(output);
                        }
                    }
                }
                _slicedQuery.Only = null;
            }

            if (startMs.HasValue && clock?.Invoke() is double endMs)
            {
                RecordSpan("app", startMs.Value, endMs);
            }
        }

        internal void RecordSpan(string thread, double startMs, double endMs)
        {
            var recording = Owner.Recording;
            if (recording is null) return;
            if (startMs < FirstSpan) FirstSpan = startMs;
            if (endMs > LastSpan) LastSpan = endMs;
            recording.WorkMs += Math.Max(0.0, endMs - startMs);
            recording.Spans.Add(new StepProfileSpan(
                Owner.Schedule, recording.Iteration, Id, Position, thread, startMs, endMs));
        }

        public void Finish()
        {
            Owner.AssertOpen();
            if (Phase != RunPhase.Started)
                throw new InvalidOperationException($"System \"{Id}\" finished outside Start/Finish.");
            if (DispatchedToWorkers && !HandedBack)
                throw new InvalidOperationException($"System \"{Id}\" finished before worker results were merged.");
            if (NextSlice != ExpectedCount)
                throw new InvalidOperationException($"System \"{Id}\" finished after running {NextSlice} of {ExpectedCount} slices.");
            if (IsLocal && !IsLeftOut) End(Owner.Retakes!);

            if (Owner.Options.Now?.Invoke() is double nowMs)
            {
                var ms = Owner.Options.SystemMs();
                ms[Id] = ms.GetValueOrDefault(Id) + Math.Max(0.0, nowMs - StartedMs);
            }
            Phase = RunPhase.Finished;
            if (Access.Exclusive) Owner.Sync();
        }

        private void End(Retakes retakes)
        {
            (HasMissed, _wentBack) = (false, false);
            _told?.Clear();
            foreach (var query in _queries.Values) query.SeenAt = 0;
            foreach (var reader in _readers.Values)
            {
                if (!reader.WasIterated) continue;
                reader.ForgetLate();
                retakes.Remember(Id, reader);
            }
        }

        public void Run()
        {
            RunSlices(0, Start());
            Finish();
        }
    }

    internal sealed class ScheduleState(string schedule, World world, ScheduleRunOptions options) : IScheduleRun
    {
        public string Schedule { get; } = schedule;
        public World World { get; } = world;
        public ScheduleRunOptions Options { get; } = options;
        public List<SystemRunState> All { get; } = [];
        public List<SystemRunState> Edit { get; } = [];
        public List<SystemRunState> ActiveSystems { get; private set; } = [];
        public SchedulePlan PlanAll { get; private set; } = null!;
        public SchedulePlan PlanEdit { get; private set; } = null!;
        public SchedulePlan ActivePlan => EditOnly ? PlanEdit : PlanAll;
        public IReadOnlyList<ISystemRun> Systems => ActiveSystems;

        public void BuildPlans()
        {
            PlanAll = new SchedulePlan(All, edit: false);
            PlanEdit = new SchedulePlan(Edit, edit: true);
        }
        public bool EditOnly { get; set; }
        public Retakes? Retakes { get; set; }
        public ScheduleRecording? Recording { get; set; }
        public uint BaseTick { get; private set; }
        public bool Began { get; set; }
        public bool Ended { get; set; }

        public ScheduleState Open()
        {
            BaseTick = World.Tick;
            if ((BaseTick % ClampEvery) + (uint)All.Count + 1u >= ClampEvery)
            {
                World.ClampTicks(unchecked(BaseTick + 1u));
            }
            ActiveSystems = EditOnly ? Edit : All;
            for (var i = 0; i < All.Count; i++)
            {
                var r = All[i];
                r.Tick = unchecked(BaseTick + (uint)i + 1u);
                r.Phase = SystemRunState.RunPhase.Ready;
                r.NextSlice = 0;
                r.DispatchedToWorkers = false;
                r.HandedBack = false;
                r.IsLeftOut = false;
                r.CoveredSlices = 0;
                r.InFlightTasks = 0;
                r.WorkerOutputs = null;
                r.FirstSpan = double.PositiveInfinity;
                r.LastSpan = double.NegativeInfinity;
            }
            return this;
        }

        public void Sync()
        {
            foreach (var r in All)
            {
                // Clear even when a replay throws, so Abort never returns an already-pooled buffer a second time.
                try
                {
                    for (var i = 0; i < r.PendingCommands.Count; i++)
                    {
                        var buf = r.PendingCommands[i];
                        try
                        {
                            if (Retakes is { } retakes) retakes.Try(buf);
                            else buf.Replay(World);
                        }
                        finally { ExecutorPools.ReturnCommands(buf); }
                    }
                }
                finally { r.PendingCommands.Clear(); }
            }
        }

        public void FlushLogs()
        {
            foreach (var r in All)
            {
                for (var i = 0; i < r.PendingLogs.Count; i++)
                {
                    var list = r.PendingLogs[i];
                    WriteEntries(r, list);
                    ExecutorPools.ReturnLogList(list);
                }
                r.PendingLogs.Clear();
                if (r.WorkerOutputs is not null)
                {
                    foreach (var output in r.WorkerOutputs)
                    {
                        if (output is null) continue;
                        WriteEntries(r, output.Logs);
                        foreach (var cmd in output.Commands) ExecutorPools.ReturnCommands(cmd);
                        ExecutorPools.ReturnOutput(output);
                    }
                    r.WorkerOutputs = null;
                }
            }
        }

        private void WriteEntries(SystemRunState run, List<BufferedLogEntry> list)
        {
            // All of it was said when the Step was made first.
            if (World.FindObjectResource<StepNumber>(StepNumber.Resource) is { Plan.Take: Take.Whole }) return;
            // What only this machine has runs once. The others say what they said before the game went back.
            var retakes = run.IsLocal ? null : Retakes;
            // What is said in a guess that came to nothing may be about that, and is said when it is certain.
            if (retakes is { HasFailed: true }) return;
            foreach (var entry in list)
            {
                switch (entry.Kind)
                {
                    case 0:
                        if (retakes?.IsNew(new(run.Id, entry.Text)) != false) Options.Log.Write(entry.Level, run.Id, entry.Text, entry.Data);
                        break;
                    case 1:
                        // A line with a key takes the place of the one there is, and one for a single Step stands there from the last.
                        if (entry.Line is { Key: null, Seconds: not 0.0 } ? retakes?.IsNew(new(run.Id, entry.Text)) == false : entry.Line.Seconds is 0.0 && retakes is { IsAgain: true }) break;
                        Options.Screen.Print(entry.Text, entry.Line.Key, entry.Line.Seconds, entry.Line.Color, entry.Line.Window);
                        break;
                    case 2:
                        Options.Screen.Clear(entry.Line.Key);
                        break;
                }
            }
        }

        public void End()
        {
            AssertOpen();
            foreach (var r in ActiveSystems)
            {
                if (r.Phase != SystemRunState.RunPhase.Finished)
                    throw new InvalidOperationException($"Schedule \"{Schedule}\" ended before System \"{r.Id}\" finished.");
            }
            World.Tick = unchecked(BaseTick + (uint)All.Count + 1u);
            Sync();
            FlushLogs();
            Ended = true;
        }

        public void Abort()
        {
            FlushLogs();
            foreach (var r in All)
            {
                for (var i = 0; i < r.PendingCommands.Count; i++)
                    ExecutorPools.ReturnCommands(r.PendingCommands[i]);
                r.PendingCommands.Clear();
            }
        }

        public void AssertOpen()
        {
            if (!Began || Ended)
                throw new InvalidOperationException($"Schedule \"{Schedule}\" used outside Begin/End.");
        }

        public void RecordCriticalPath(ScheduleRecording recording)
        {
            SystemRunState? last = null;
            foreach (var run in ActiveSystems)
            {
                SystemRunState? pred = null;
                foreach (var before in run.After)
                {
                    var cand = ActiveSystems[before];
                    if (cand.PathMs > (pred?.PathMs ?? 0.0)) pred = cand;
                }
                run.Predecessor = pred;
                var dur = double.IsFinite(run.FirstSpan) && double.IsFinite(run.LastSpan)
                    ? Math.Max(0.0, run.LastSpan - run.FirstSpan)
                    : 0.0;
                run.PathMs = (pred?.PathMs ?? 0.0) + dur;
                if (last is null || run.PathMs > last.PathMs) last = run;
            }
            if (last is null) return;
            recording.CriticalPathMs += last.PathMs;
            var path = recording.CriticalPath;
            var start = path.Count;
            for (var cur = last; cur is not null; cur = cur.Predecessor) path.Add(cur.Id);
            path.Reverse(start, path.Count - start);
        }
    }
}

/// <summary>Reference single-threaded Executor running every System sequentially in linear order.</summary>
public sealed class SingleThreadExecutor(ExecutorContext context) : IExecutor
{
    public string Kind => "single";

    public void Run(string schedule)
    {
        var run = context.Begin(schedule);
        var systems = run.Systems;
        for (var i = 0; i < systems.Count; i++) systems[i].Run();
        run.End();
    }

    public void Dispose() { }
}

/// <summary>
/// Pre-warmed shared-memory .NET worker-thread Executor that runs non-conflicting Systems and
/// interleaved query Slices concurrently, keeping Pinned and Exclusive Systems strictly on the App thread
/// and merging Commands, Messages, Logs, and Screen prints in exact deterministic order.
/// </summary>
public sealed class ParallelExecutor : IExecutor
{
    private readonly record struct WorkItem(
        ScheduleRuns.SystemRunState Run,
        int From,
        int To,
        Func<double?>? Clock);

    private readonly record struct DoneItem(
        ScheduleRuns.SystemRunState Run,
        int From,
        SliceOutput?[]? Outputs,
        string ThreadLabel,
        double? StartMs,
        double? EndMs,
        Exception? Error);

    private readonly ExecutorContext _context;
    private readonly ScheduleRuns _runs;
    private readonly Thread[] _threads;
    private readonly object _workLock = new();
    private readonly Queue<WorkItem> _workQueue = new();
    private readonly object _doneLock = new();
    private readonly Queue<DoneItem> _doneQueue = new();
    private int _idleWorkers;
    private int _inFlight;
    private bool _disposed;

    // Reusable App-thread scheduling scratch buffers (avoiding per-schedule-run DAG/list allocations).
    private int[] _waiting = [];
    private List<int> _ready = [];
    private List<int> _held = [];
    private readonly List<ScheduleRuns.SystemRunState> _empty = [];
    private readonly List<ScheduleRuns.SystemRunState> _pending = [];
    private readonly List<ScheduleRuns.SystemRunState> _finished = [];

    public ParallelExecutor(ExecutorContext context, ScheduleRuns runs, int workers)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workers, 1);
        _context = context;
        _runs = runs;
        Workers = workers;
        _idleWorkers = workers;
        _runs.SettleWorkers = Settle;

        _threads = new Thread[workers];
        for (var i = 0; i < workers; i++)
        {
            var workerId = i + 1;
            var label = workerId.ToString(CultureInfo.InvariantCulture);
            var t = new Thread(() => WorkerLoop(label))
            {
                IsBackground = true,
                Name = $"icicle-worker-{workerId}",
            };
            t.Start();
            _threads[i] = t;
        }
    }

    public string Kind => "parallel";
    public int Workers { get; }

    private void WorkerLoop(string threadLabel)
    {
        for (;;)
        {
            WorkItem item;
            lock (_workLock)
            {
                while (!_disposed && _workQueue.Count == 0)
                {
                    Monitor.Wait(_workLock);
                }
                if (_disposed) return;
                item = _workQueue.Dequeue();
            }

            var startMs = item.Clock?.Invoke();
            var slotCount = item.Run.Sliced ? Math.Max(0, item.To - item.From) : 1;
            var outputs = new SliceOutput?[slotCount];
            Exception? error = null;
            try
            {
                item.Run.ExecuteIsolatedRange(item.From, item.To, outputs);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            var endMs = startMs.HasValue ? item.Clock?.Invoke() : null;

            lock (_doneLock)
            {
                _idleWorkers++;
                _inFlight--;
                _doneQueue.Enqueue(new DoneItem(item.Run, item.From, outputs, threadLabel, startMs, endMs, error));
                Monitor.PulseAll(_doneLock);
            }
        }
    }

    private void Submit(ScheduleRuns.SystemRunState run, int from, int to)
    {
        if (!run.DispatchedToWorkers)
        {
            run.DispatchedToWorkers = true;
            run.WorkerOutputs = new SliceOutput?[run.ExpectedCount];
        }
        run.CoveredSlices += run.Sliced ? (to - from) : 1;
        if (run.Sliced && from == to) return;

        run.InFlightTasks++;
        lock (_doneLock)
        {
            _idleWorkers--;
            _inFlight++;
        }
        var clock = run.Owner.Recording is not null ? run.Owner.Options.Now : null;
        lock (_workLock)
        {
            _workQueue.Enqueue(new WorkItem(run, from, to, clock));
            Monitor.Pulse(_workLock);
        }
    }

    private List<ScheduleRuns.SystemRunState> PollCompleted(bool wait, List<ScheduleRuns.SystemRunState> pending)
    {
        Exception? firstError = null;

        void DrainDone()
        {
            while (_doneQueue.Count > 0)
            {
                var d = _doneQueue.Dequeue();
                if (d.Outputs is not null && d.Run.WorkerOutputs is not null)
                {
                    for (var i = 0; i < d.Outputs.Length; i++)
                    {
                        if (d.Outputs[i] is not null) d.Run.WorkerOutputs[d.From + i] = d.Outputs[i];
                    }
                }
                if (d.StartMs.HasValue && d.EndMs.HasValue)
                {
                    d.Run.RecordSpan(d.ThreadLabel, d.StartMs.Value, d.EndMs.Value);
                }
                d.Run.InFlightTasks--;
                if (d.Error is not null && firstError is null) firstError = d.Error;
            }
        }

        static bool IsComplete(ScheduleRuns.SystemRunState r) =>
            !r.HandedBack && r.InFlightTasks == 0 && r.CoveredSlices == r.ExpectedCount;

        lock (_doneLock)
        {
            DrainDone();
            while (wait && firstError is null && !pending.Any(IsComplete) && pending.Any(static r => r.InFlightTasks > 0))
            {
                Monitor.Wait(_doneLock);
                DrainDone();
            }
        }

        if (firstError is not null)
        {
            ExceptionDispatchInfo.Capture(firstError).Throw();
        }

        var finished = _finished;
        finished.Clear();
        for (var i = pending.Count - 1; i >= 0; i--)
        {
            if (IsComplete(pending[i]))
            {
                var r = pending[i];
                pending.RemoveAt(i);
                r.MergeWorkerOutputs();
                finished.Add(r);
            }
        }
        if (finished.Count > 1) finished.Sort(static (a, b) => a.Position.CompareTo(b.Position));
        return finished;
    }

    private void Settle()
    {
        lock (_workLock)
        {
            while (_workQueue.Count > 0)
            {
                var dropped = _workQueue.Dequeue();
                lock (_doneLock)
                {
                    _idleWorkers++;
                    _inFlight--;
                    dropped.Run.InFlightTasks--;
                }
            }
        }
        lock (_doneLock)
        {
            while (_inFlight > 0) Monitor.Wait(_doneLock);
            _doneQueue.Clear();
        }
    }

    public void Run(string schedule)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var s = (ScheduleRuns.ScheduleState)_context.Begin(schedule);
        var plan = s.ActivePlan;
        var systems = s.ActiveSystems;
        var count = plan.Count;

        if (_waiting.Length < count) _waiting = new int[count];
        plan.InDegree.CopyTo(_waiting, 0);
        var waiting = _waiting;
        var next = plan.Next;

        var ready = _ready;
        var held = _held;
        ready.Clear();
        held.Clear();
        foreach (var rIdx in plan.InitialReady) ready.Add(rIdx);

        var pending = _pending;
        var empty = _empty;
        pending.Clear();
        empty.Clear();
        var finishedCount = 0;

        void FinishRun(ScheduleRuns.SystemRunState r)
        {
            r.Finish();
            finishedCount++;
            var dependents = next[r.ActiveIndex];
            if (dependents.Length > 0)
            {
                var added = false;
                for (var di = 0; di < dependents.Length; di++)
                {
                    var depIdx = dependents[di];
                    if (--waiting[depIdx] == 0)
                    {
                        ready.Add(depIdx);
                        added = true;
                    }
                }
                if (added && ready.Count > 1) ready.Sort();
            }
        }

        while (finishedCount < count)
        {
            var doneNow = PollCompleted(false, pending);
            for (var di = 0; di < doneNow.Count; di++) FinishRun(doneNow[di]);

            held.Clear();
            empty.Clear();
            var readySliced = 0;
            for (var ri = 0; ri < ready.Count; ri++)
            {
                var cand = systems[ready[ri]];
                if (cand.Sliced && !cand.Access.Pinned) readySliced++;
            }
            var tasksPerSliced = (Workers + Math.Max(1, readySliced) - 1) / Math.Max(1, readySliced);

            for (var ri = 0; ri < ready.Count; ri++)
            {
                var i = ready[ri];
                var r = systems[i];
                int idle;
                lock (_doneLock) idle = _idleWorkers;

                if (r.Access.Pinned || (!r.Sliced && idle <= 0))
                {
                    held.Add(i);
                    continue;
                }

                var slices = r.Start();
                if (r.IsLeftOut)
                {
                    empty.Add(r);
                }
                else if (!r.Sliced)
                {
                    pending.Add(r);
                    Submit(r, 0, 0);
                }
                else if (slices == 0)
                {
                    empty.Add(r);
                }
                else
                {
                    pending.Add(r);
                    for (var k = 0; k < tasksPerSliced; k++)
                    {
                        var from = (k * slices) / tasksPerSliced;
                        var to = ((k + 1) * slices) / tasksPerSliced;
                        Submit(r, from, to);
                    }
                }
            }

            (ready, held) = (held, ready);
            _ready = ready;
            _held = held;
            if (empty.Count > 0)
            {
                for (var ei = 0; ei < empty.Count; ei++) FinishRun(empty[ei]);
                continue;
            }

            var hereIdx = -1;
            for (var k = 0; k < ready.Count; k++)
            {
                if (systems[ready[k]].Access.Pinned) { hereIdx = k; break; }
            }
            if (hereIdx < 0 && ready.Count > 0) hereIdx = 0;

            if (hereIdx >= 0)
            {
                var sysIdx = ready[hereIdx];
                ready.RemoveAt(hereIdx);
                var r = systems[sysIdx];
                r.RunSlices(0, r.Start());
                FinishRun(r);
            }
            else
            {
                var doneWait = PollCompleted(true, pending);
                for (var di = 0; di < doneWait.Count; di++) FinishRun(doneWait[di]);
            }
        }

        s.End();
    }

    public void Dispose()
    {
        lock (_workLock)
        {
            if (_disposed) return;
            _disposed = true;
            Monitor.PulseAll(_workLock);
        }
        foreach (var t in _threads)
        {
            t.Join();
        }
        _runs.SettleWorkers = null;
    }
}
