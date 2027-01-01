using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>
/// Whether a System also runs while the game does not play: in Edit Mode, and in <see cref="CoreSchedules.PostUpdate"/> and
/// <see cref="CoreSchedules.Last"/> while the game is paused.
/// </summary>
public enum EditPolicy
{
    /// <summary>It runs then too, as something that only shows the World has to.</summary>
    Run,
    /// <summary>It runs only while the game plays.</summary>
    Skip,
}

public enum AmbiguityPolicy
{
    Warn,
    Error,
}

/// <summary>Built-in Schedule identifiers forming the Step's main sequence.</summary>
public static class CoreSchedules
{
    /// <summary>Once, in the first Step of the game, before First: sets things up.</summary>
    public const string Startup = "icicle.startup";
    /// <summary>At the start of every Step, also while the game is paused: takes in input, loaded Assets and Scenes.</summary>
    public const string First = "icicle.first";
    /// <summary>Not at all, once or several times in a Step, each for the same short time: physics and characters move here.</summary>
    public const string FixedUpdate = "icicle.fixedUpdate";
    /// <summary>Once in every Step while the game is not paused, after FixedUpdate: the rules of the game.</summary>
    public const string Update = "icicle.update";
    /// <summary>After Update: animation, the places of Entities in the world, poses and sounds follow what the game did.</summary>
    public const string PostUpdate = "icicle.postUpdate";
    /// <summary>At the end of the game part of a Step, before anything is drawn.</summary>
    public const string Last = "icicle.last";
    /// <summary>Copies what will be drawn out of the World.</summary>
    public const string Extract = "icicle.extract";
    /// <summary>Draws the frame.</summary>
    public const string Render = "icicle.render";

    public static IReadOnlyList<string> Main { get; } =
    [
        Startup,
        First,
        FixedUpdate,
        Update,
        PostUpdate,
        Last,
        Extract,
        Render,
    ];
}

/// <summary>A named Schedule registered in the App's main sequence.</summary>
public sealed class ScheduleDefinition(string id, EditPolicy? edit = null, Anchors? anchors = null) : IDefinedEntry
{
    public static RegistryKind<ScheduleDefinition> Kind { get; } = new(
        "icicle.schedule",
        [Verb.Add, Verb.Order]);

    public string Id { get; } = id;
    public EditPolicy? Edit { get; } = edit;
    public Anchors? Anchors { get; } = anchors;

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app)
    {
        app.Add(Kind, this);
        if (Anchors is { HasAny: true }) app.Order(Kind, Id, Anchors);
    }
}

/// <summary>A named group of Systems targeted collectively by ordering constraints or disable overrides.</summary>
public sealed class SystemSetDefinition(string id, Anchors? anchors = null) : IDefinedEntry
{
    public static RegistryKind<SystemSetDefinition> Kind { get; } = new(
        "icicle.systemSet",
        [Verb.Add, Verb.Disable, Verb.Order]);

    public string Id { get; } = id;
    public Anchors? Anchors { get; } = anchors;

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app)
    {
        app.Add(Kind, this);
        if (Anchors is { HasAny: true }) app.Order(Kind, Id, Anchors);
    }
}

public sealed record SystemPlacementOptions(
    IReadOnlyList<string>? In = null,
    IReadOnlyList<string>? Before = null,
    IReadOnlyList<string>? After = null);

public sealed record SystemPlacement(string Schedule, IReadOnlyList<string> Sets);

public enum SystemParamKind
{
    Query,
    Resource,
    World,
    Commands,
    Messages,
    Log,
    Screen,
    Hierarchy,
}

/// <summary>Declarative descriptor of a parameter requested by a <see cref="SystemDefinition"/>.</summary>
public sealed class SystemParam
{
    private SystemParam(
        SystemParamKind kind,
        QuerySpec? querySpec = null,
        ResourceDefinition? resource = null,
        MessageDefinition? message = null,
        bool isWrite = false,
        bool isOptional = false)
    {
        Kind = kind;
        QuerySpec = querySpec;
        Resource = resource;
        Message = message;
        IsWrite = isWrite;
        IsOptional = isOptional;
    }

    public SystemParamKind Kind { get; }
    public QuerySpec? QuerySpec { get; }
    public ResourceDefinition? Resource { get; }
    public MessageDefinition? Message { get; }
    public bool IsWrite { get; }

    /// <summary>Whether no Plugin of the App has to register the Resource.</summary>
    public bool IsOptional { get; }

    public static SystemParam Query(IReadOnlyList<QueryTerm> terms, QueryFilter? filter = null) =>
        new(SystemParamKind.Query, querySpec: new QuerySpec(terms, filter));

    internal static SystemParam Query(QuerySpec spec) => new(SystemParamKind.Query, querySpec: spec);

    public static SystemParam ParallelQuery(
        IReadOnlyList<QueryTerm> terms,
        QueryFilter? filter = null,
        int? slicePartitions = null) =>
        new(SystemParamKind.Query, querySpec: new QuerySpec(terms, filter, IsParallel: true, SlicePartitions: slicePartitions));

    public static SystemParam Res(ResourceDefinition resource) =>
        new(SystemParamKind.Resource, resource: resource, isWrite: false);

    /// <summary>A Resource to read that no Plugin of the App may register.</summary>
    public static SystemParam ResOpt(ResourceDefinition resource) =>
        new(SystemParamKind.Resource, resource: resource, isWrite: false, isOptional: true);

    public static SystemParam ResMut(ResourceDefinition resource) =>
        new(SystemParamKind.Resource, resource: resource, isWrite: true);

    public static SystemParam World() => new(SystemParamKind.World);
    public static SystemParam Commands() => new(SystemParamKind.Commands);

    public static SystemParam ReadMessages(MessageDefinition message) =>
        new(SystemParamKind.Messages, message: message, isWrite: false);

    public static SystemParam WriteMessages(MessageDefinition message) =>
        new(SystemParamKind.Messages, message: message, isWrite: true);

    public static SystemParam Log() => new(SystemParamKind.Log);
    public static SystemParam Screen() => new(SystemParamKind.Screen);
    public static SystemParam Hierarchy() => new(SystemParamKind.Hierarchy);
}

/// <summary>Static access signature used for conflict detection, pinning, and DAG scheduling.</summary>
public sealed record SystemAccess(
    IReadOnlyList<string> Read,
    IReadOnlyList<string> Write,
    bool Exclusive,
    bool Pinned)
{
    public bool ConflictsWith(SystemAccess other)
    {
        if (Exclusive || other.Exclusive) return true;
        foreach (var w in Write)
        {
            if (Contains(other.Write, w) || Contains(other.Read, w)) return true;
        }
        foreach (var w in other.Write)
        {
            if (Contains(Read, w)) return true;
        }
        return false;
    }

    private static bool Contains(IReadOnlyList<string> list, string item)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], item, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static SystemAccess Of(SystemDefinition system)
    {
        var read = new HashSet<string>(StringComparer.Ordinal);
        var write = new HashSet<string>(StringComparer.Ordinal);
        var exclusive = false;
        var pinned = system.Pinned;

        foreach (var p in system.Params.Values)
        {
            switch (p.Kind)
            {
                case SystemParamKind.Query:
                    foreach (var term in p.QuerySpec!.Terms)
                    {
                        (term.Access == QueryAccess.Write ? write : read).Add(term.Component.Id);
                        if (term.Component.IsObject) pinned = true;
                    }
                    if (p.QuerySpec.Filter?.Changed is not null)
                    {
                        foreach (var c in p.QuerySpec.Filter.Changed) read.Add(c.Id);
                    }
                    break;
                case SystemParamKind.World:
                    exclusive = true;
                    pinned = true;
                    break;
                case SystemParamKind.Messages:
                    (p.IsWrite ? write : read).Add(p.Message!.Id);
                    break;
                case SystemParamKind.Hierarchy:
                    read.Add("icicle.Hierarchy");
                    break;
                case SystemParamKind.Resource:
                    (p.IsWrite ? write : read).Add(p.Resource!.Id);
                    if (p.Resource.IsObject && (p.IsWrite || !p.Resource.ThreadSafe)) pinned = true;
                    break;
            }
        }

        var sortedRead = read.Where(id => !write.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var sortedWrite = write.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        return new SystemAccess(sortedRead, sortedWrite, exclusive, pinned);
    }
}

/// <summary>Bound per-run or per-slice execution context passed into a System's callback.</summary>
public sealed class SystemContext : ISystemParam<SystemContext>
{
    static SystemParam? ISystemParam<SystemContext>.Declare() => null;
    static SystemContext ISystemParam<SystemContext>.Bind(SystemContext context, string name) => context;

    private readonly World _world;
    private readonly Dictionary<string, Query> _queries;
    private readonly Dictionary<string, ResourceDefinition> _resources;
    private readonly Dictionary<string, bool> _resourceWritable;
    private readonly Dictionary<string, MessageReader> _readers;
    private readonly Dictionary<string, MessageWriter> _writers;
    private readonly Dictionary<string, Commands> _commands;
    private readonly Commands? _defaultCommands;
    private readonly SystemLogger? _logger;
    private readonly ScreenPrinter? _screen;
    private readonly bool _hasWorld;
    private readonly bool _hasHierarchy;

    internal SystemContext(
        World world,
        uint tick,
        Dictionary<string, Query> queries,
        Dictionary<string, ResourceDefinition> resources,
        Dictionary<string, bool> resourceWritable,
        Dictionary<string, MessageReader> readers,
        Dictionary<string, MessageWriter> writers,
        Dictionary<string, Commands> commands,
        Commands? defaultCommands,
        SystemLogger? logger,
        ScreenPrinter? screen,
        bool hasWorld,
        bool hasHierarchy,
        QuerySlice? slice,
        bool isEditMode = false)
    {
        _world = world;
        Tick = tick;
        _queries = queries;
        _resources = resources;
        _resourceWritable = resourceWritable;
        _readers = readers;
        _writers = writers;
        _commands = commands;
        _defaultCommands = defaultCommands;
        _logger = logger;
        _screen = screen;
        _hasWorld = hasWorld;
        _hasHierarchy = hasHierarchy;
        CurrentSlice = slice;
        IsEditMode = isEditMode;
    }

    public uint Tick { get; private set; }
    public QuerySlice? CurrentSlice { get; private set; }
    public bool IsEditMode { get; }

    /// <summary>
    /// Whether the World went back since this System, which only this machine has, ran last: another player did something else than was
    /// guessed. It may be a little earlier or later than it was, or where it never was.
    /// </summary>
    public bool WentBack { get; internal set; }

    /// <summary>The World whatever the System declared, to ask which Entities live or to key what it keeps beside the World. What it reads or writes of Components it still declares.</summary>
    internal World UndeclaredWorld => _world;

    internal void Reset(uint tick, QuerySlice? slice)
    {
        Tick = tick;
        CurrentSlice = slice;
    }

    public Query Query(string name) => _queries[name];

    public World World => _hasWorld
        ? _world
        : throw new InvalidOperationException("System did not declare a World parameter.");

    public Hierarchy Hierarchy => _hasHierarchy || _hasWorld
        ? _world
        : throw new InvalidOperationException("System did not declare a Hierarchy parameter.");

    public Commands Commands => _defaultCommands
        ?? throw new InvalidOperationException("System did not declare a Commands parameter.");

    public Commands CommandsOf(string name) => _commands[name];

    /// <summary>The Resource <paramref name="name"/>: the object an Object Resource holds, or the value of a Resource defined with <typeparamref name="T"/>, which allocates nothing.</summary>
    public T Resource<T>(string name)
    {
        var def = _resources[name];
        if (def is ResourceDefinition<T> typed)
            return typed.Of(_world) ?? throw new InvalidOperationException($"Resource \"{def.Id}\" has not been inserted.");
        if (!def.IsObject) throw new InvalidOperationException($"Resource \"{def.Id}\" does not hold a {typeof(T).Name}.");
        var val = _world.GetObjectResource<T>(def);
        if (val is null)
            throw new InvalidOperationException($"Resource \"{def.Id}\" has not been inserted.");
        return val;
    }

    public bool TryResource<T>(string name, out T value) where T : class
    {
        var def = _resources[name];
        if (!def.IsObject)
            throw new InvalidOperationException($"Resource \"{def.Id}\" is not an Object Resource, so it is always there; use Resource<T>.");
        var val = _world.GetObjectResource<T>(def);
        if (val is null)
        {
            value = null!;
            return false;
        }
        value = val;
        return true;
    }

    public Dictionary<string, object?> ReadResource(string name) => _world.GetResource(_resources[name]);

    /// <summary>Replaces the value of the Resource <paramref name="name"/>, which is defined with <typeparamref name="T"/>.</summary>
    public void SetResource<T>(string name, in T value) where T : unmanaged
    {
        if (!_resourceWritable[name]) throw new InvalidOperationException($"Resource parameter \"{name}\" is read-only.");
        var def = _resources[name];
        if (def is not ResourceDefinition<T> typed) throw new InvalidOperationException($"Resource \"{def.Id}\" does not hold a {typeof(T).Name}.");
        _world.SetResource(typed, in value);
    }

    public ReadOnlySpan<uint> ReadResourceWords(string name) => _world.GetResourceWords(_resources[name]);

    public MessageReader MessagesReader(string name) => _readers[name];

    public MessageWriter MessagesWriter(string name) => _writers[name];

    public SystemLogger Logger => _logger
        ?? throw new InvalidOperationException("System did not declare a Log parameter.");

    public ScreenPrinter Screen => _screen
        ?? throw new InvalidOperationException("System did not declare a Screen parameter.");
}

/// <summary>An executable ECS System with declared parameter access and optional Schedule placement.</summary>
public sealed partial class SystemDefinition : IDefinedEntry
{
    public static RegistryKind<SystemDefinition> Kind { get; } = new(
        "icicle.system",
        [Verb.Add, Verb.Replace, Verb.Disable, Verb.Order],
        anchorKinds: [SystemSetDefinition.Kind]);

    private SystemDefinition(
        string id,
        IReadOnlyDictionary<string, SystemParam> parameters,
        Action<SystemContext> run,
        Action<SystemContext, IReadOnlyList<QuerySlice>>? runSlices,
        bool pinned,
        EditPolicy? edit,
        string? parallelParam,
        int? slicePartitions,
        string? schedule,
        SystemPlacementOptions? placement,
        bool? local)
    {
        _local = local;
        Id = id;
        Params = parameters;
        Run = run;
        RunSlices = runSlices;
        Pinned = pinned;
        Edit = edit;
        ParallelParam = parallelParam;
        SlicePartitions = slicePartitions;
        Schedule = schedule;
        Placement = placement;
    }

    public string Id { get; }
    public IReadOnlyDictionary<string, SystemParam> Params { get; }
    public Action<SystemContext> Run { get; }
    public Action<SystemContext, IReadOnlyList<QuerySlice>>? RunSlices { get; }

    internal void RunBody(SystemContext context, IReadOnlyList<QuerySlice>? slices)
    {
        if (slices is null) Run(context);
        else RunSlices!(context, slices);
    }

    public bool Pinned { get; }
    public EditPolicy? Edit { get; }
    public string? ParallelParam { get; }
    public int? SlicePartitions { get; }
    public string? Schedule { get; }
    public SystemPlacementOptions? Placement { get; }

    private readonly bool? _local;

    /// <summary>
    /// Whether only this machine has it in a game for several players. Such a System runs once in each Step, however often the game goes
    /// back over it, and writes nothing that the others have too. Without a word in its definition it is one when it takes something
    /// local and writes nothing for all. To save is nothing local: a save waits until its Step is certain.
    /// </summary>
    internal bool IsLocal => _local ?? (WritesForAll is null && Params.Values.Any(static param => param.Resource is { IsLocal: true } resource && resource != StoragePlugin.Resource));

    /// <summary>The first thing it takes that is another one at each player; null for nothing.</summary>
    internal ResourceDefinition? TakesLocal => Params.Values.FirstOrDefault(static param => param.Resource is { IsLocal: true })?.Resource;

    /// <summary>The first thing it changes for all players; null for nothing. What it does with the whole World, or to an object that it does not ask for as <see cref="ResMut{T}"/>, is not seen. To ask for an Asset is nothing for all: the store knows who asked.</summary>
    internal string? WritesForAll => Params.Values.Select(static param => param switch
    {
        { Kind: SystemParamKind.Commands } => "through Commands",
        { QuerySpec: { } query } => query.Terms.FirstOrDefault(static term => term.Access == QueryAccess.Write)?.Component.Id,
        { Resource: { IsLocal: false } resource, IsWrite: true } when resource != AssetStore.Resource => resource.Id,
        { Message: { IsLocal: false } message, IsWrite: true } => $"the Message {message.Id}",
        _ => null,
    }).FirstOrDefault(static what => what is not null);

    private IReadOnlyList<IIdentified> _mayLack = [];

    /// <summary>
    /// This System, for an App in which no Plugin may register <paramref name="definitions"/> either: there its Queries of such a
    /// Component match nothing. Without this, an App with a System that names what nobody registers is not built.
    /// </summary>
    public SystemDefinition MayLack(params IReadOnlyList<IIdentified> definitions)
    {
        var copy = (SystemDefinition)MemberwiseClone();
        copy._mayLack = [.. _mayLack, .. definitions];
        return copy;
    }

    /// <summary>The Components, Resources and Messages that some Plugin has to register for this System, each with the name of its kind.</summary>
    internal IEnumerable<(string Kind, IIdentified Definition)> Needs() => Params.Values.SelectMany(static param => param switch
    {
        { QuerySpec: { } query } => query.Terms.Select(static term => term.Component)
            .Concat(query.Filter?.With ?? []).Concat(query.Filter?.Without ?? []).Concat(query.Filter?.Changed ?? [])
            .Select(static c => ("Component", (IIdentified)c)),
        { Resource: { } resource, IsOptional: false } => [("Resource", resource)],
        { Message.Tracks: { } component } => [("Component", component)],
        { Message: { } message } => [("Message", message)],
        _ => Enumerable.Empty<(string, IIdentified)>(),
    }).Where(need => !_mayLack.Contains(need.Item2)).Distinct();

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app)
    {
        if (Schedule is null)
        {
            app.Add(Kind, this);
        }
        else
        {
            app.AddSystems(Schedule, [this], Placement);
        }
    }

    public static SystemDefinition Define(
        string id,
        Action<SystemContext> run,
        Dictionary<string, SystemParam>? paramsMap = null,
        Action<SystemContext, IReadOnlyList<QuerySlice>>? runSlices = null,
        bool pinned = false,
        EditPolicy? edit = null,
        string? on = null,
        IReadOnlyList<string>? @in = null,
        IReadOnlyList<string>? before = null,
        IReadOnlyList<string>? after = null,
        bool? local = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(run);
        var map = paramsMap is null
            ? new Dictionary<string, SystemParam>(StringComparer.Ordinal)
            : new Dictionary<string, SystemParam>(paramsMap, StringComparer.Ordinal);

        string? parallel = null;
        int? slicePartitions = null;
        foreach (var (key, param) in map)
        {
            if (param.Kind == SystemParamKind.Query && param.QuerySpec!.IsParallel)
            {
                if (parallel is not null)
                {
                    throw new InvalidOperationException(
                        $"System \"{id}\" declares multiple parallelQuery parameters (\"{parallel}\" and \"{key}\"); at most one is allowed.");
                }
                parallel = key;
                slicePartitions = param.QuerySpec.SlicePartitions;
            }
        }

        var placement = (@in is not null || before is not null || after is not null)
            ? new SystemPlacementOptions(@in, before, after)
            : null;

        return new SystemDefinition(id, map, run, runSlices, pinned, edit, parallel, slicePartitions, on, placement, local);
    }
}

public sealed record FrozenSystem(
    RegistryEntry<SystemDefinition> Entry,
    bool Enabled,
    SystemAccess Access,
    EditPolicy Edit);

public sealed record FrozenSchedule(
    string Id,
    IReadOnlyList<FrozenSystem> Systems);

public sealed record ScheduleSystemReport(
    string Id,
    string Plugin,
    string? OverriddenBy,
    bool Enabled,
    IReadOnlyList<string> Sets,
    IReadOnlyList<string> Before,
    IReadOnlyList<string> After,
    IReadOnlyList<string> Read,
    IReadOnlyList<string> Write,
    bool Exclusive,
    bool Pinned,
    EditPolicy Edit,
    string? Parallel,
    int? SlicePartitions);

public sealed record ScheduleReportEntry(
    string Id,
    IReadOnlyList<ScheduleSystemReport> Systems,
    IReadOnlyList<(string First, string Second)> Conflicts,
    IReadOnlyList<(string First, string Second)> Ambiguities);

public sealed record ScheduleReport(
    IReadOnlyList<ScheduleReportEntry> Schedules,
    string Hash);

public sealed record BuiltSchedules(
    IReadOnlyList<FrozenSchedule> Schedules,
    ScheduleReport Report);

/// <summary>Builds linearized <see cref="FrozenSchedule"/> sequences using earliest-registered Kahn sorting.</summary>
public static class ScheduleBuilder
{
    public static BuiltSchedules Build(
        IRegistry registry,
        IReadOnlyDictionary<string, SystemPlacement> placements,
        AmbiguityPolicy ambiguity = AmbiguityPolicy.Warn)
    {
        var issues = new List<BuildIssue>();
        var scheduleEntries = registry.GetEntries(ScheduleDefinition.Kind);
        var scheduleIds = scheduleEntries.Select(e => e.Id).ToArray();
        var scheduleIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < scheduleIds.Length; i++) scheduleIndex[scheduleIds[i]] = i;

        var sets = registry.GetEntries(SystemSetDefinition.Kind)
            .ToDictionary(e => e.Id, StringComparer.Ordinal);
        var systems = registry.GetEntries(SystemDefinition.Kind);

        var mainEdges = new List<(int From, int To)>();
        for (var i = 0; i < scheduleEntries.Count; i++)
        {
            AddEdges(mainEdges, i, scheduleEntries[i].Before, scheduleEntries[i].After,
                id => scheduleIndex.TryGetValue(id, out var idx) ? [idx] : []);
        }
        var (mainOrder, mainStuck) = Linearize(scheduleIds.Length, mainEdges);
        if (mainStuck.Count > 0)
        {
            var ids = mainStuck.Select(i => scheduleIds[i]).ToArray();
            issues.Add(CycleIssue(ScheduleDefinition.Kind.Id, "Step", ids, ids));
        }

        HashSet<string> registered =
        [
            .. registry.GetEntries(ComponentDefinition.Kind).Select(static e => e.Id),
            .. registry.GetEntries(ResourceDefinition.Kind).Select(static e => e.Id),
            .. registry.GetEntries(MessageDefinition.Kind).Select(static e => e.Id),
        ];
        foreach (var entry in systems)
        {
            if (!placements.TryGetValue(entry.Id, out var placement))
            {
                issues.Add(new BuildIssue(
                    "schedule/unplaced",
                    $"System \"{entry.Id}\" (Plugin \"{entry.Plugin}\") is not in any Schedule.",
                    entry.Plugin,
                    entry.Id,
                    SystemDefinition.Kind.Id,
                    [entry.Plugin],
                    "Add Systems with AddSystems or specify `on`."));
            }
            else
            {
                if (!scheduleIndex.ContainsKey(placement.Schedule))
                {
                    issues.Add(new BuildIssue(
                        "registry/unknown-id",
                        $"System \"{entry.Id}\" (Plugin \"{entry.Plugin}\") is added to {ScheduleDefinition.Kind.Id} \"{placement.Schedule}\", which is not registered.",
                        entry.Plugin,
                        placement.Schedule,
                        ScheduleDefinition.Kind.Id,
                        [entry.Plugin]));
                }
                foreach (var set in placement.Sets)
                {
                    if (!sets.ContainsKey(set))
                    {
                        issues.Add(new BuildIssue(
                            "registry/unknown-id",
                            $"System \"{entry.Id}\" (Plugin \"{entry.Plugin}\") is added to {SystemSetDefinition.Kind.Id} \"{set}\", which is not registered.",
                            entry.Plugin,
                            set,
                            SystemSetDefinition.Kind.Id,
                            [entry.Plugin]));
                    }
                }
            }

            foreach (var (kind, definition) in entry.Enabled ? entry.Value.Needs() : [])
            {
                if (registered.Contains(definition.Id)) continue;
                issues.Add(new BuildIssue(
                    "system/unregistered",
                    $"System \"{entry.Id}\" uses the {kind} \"{definition.Id}\", which no Plugin of this App registers.",
                    entry.Plugin,
                    entry.Id,
                    SystemDefinition.Kind.Id,
                    [entry.Plugin],
                    registry.HowToRegister(definition.Id))
                { TurnOn = registry.OffPluginsOf(definition.Id) });
            }

            var slicingError = ValidateSlicing(entry.Value, placement?.Schedule);
            if (slicingError is not null)
            {
                issues.Add(new BuildIssue(
                    "system/parallel",
                    slicingError,
                    entry.Plugin,
                    entry.Id,
                    SystemDefinition.Kind.Id,
                    [entry.Plugin]));
            }
        }

        // An order between Systems that never share a Schedule would hold for nothing.
        var schedulesOf = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var (system, placement) in placements)
        {
            foreach (var id in placement.Sets.Prepend(system))
            {
                if (!schedulesOf.TryGetValue(id, out var own)) schedulesOf[id] = own = new SortedSet<string>(StringComparer.Ordinal);
                own.Add(placement.Schedule);
            }
        }
        string Named(string id) =>
            $"{(sets.ContainsKey(id) ? "System Set" : "System")} \"{id}\" in Schedule {string.Join(", ", schedulesOf[id].Select(static s => $"\"{s}\""))}";
        void CheckOrder(string kind, string id, string plugin, IReadOnlyList<string> before, IReadOnlyList<string> after)
        {
            if (!schedulesOf.TryGetValue(id, out var own)) return;
            foreach (var (relation, anchor) in before.Select(static a => ("before", a)).Concat(after.Select(static a => ("after", a))))
            {
                if (!schedulesOf.TryGetValue(anchor, out var placed) || own.Overlaps(placed)) continue;
                issues.Add(new BuildIssue(
                    "schedule/order",
                    $"{Named(id)} (Plugin \"{plugin}\") is ordered {relation} {Named(anchor)}.",
                    plugin,
                    id,
                    kind,
                    [plugin],
                    "Order Systems of one Schedule, or order the Schedules."));
            }
        }
        foreach (var entry in systems) CheckOrder(SystemDefinition.Kind.Id, entry.Id, entry.Plugin, entry.Before, entry.After);
        foreach (var entry in sets.Values) CheckOrder(SystemSetDefinition.Kind.Id, entry.Id, entry.Plugin, entry.Before, entry.After);

        var frozenSchedules = new List<FrozenSchedule>();
        var reportEntries = new List<ScheduleReportEntry>();

        foreach (var schedIdx in mainOrder)
        {
            var schedEntry = scheduleEntries[schedIdx];
            var schedId = schedEntry.Id;
            var members = systems
                .Where(e => placements.TryGetValue(e.Id, out var pl) && string.Equals(pl.Schedule, schedId, StringComparison.Ordinal))
                .ToArray();

            IReadOnlyList<string> SetsOf(RegistryEntry<SystemDefinition> e) =>
                placements.TryGetValue(e.Id, out var pl) ? pl.Sets : [];

            List<int> InSet(string setId)
            {
                var list = new List<int>();
                for (var i = 0; i < members.Length; i++)
                {
                    if (SetsOf(members[i]).Contains(setId, StringComparer.Ordinal)) list.Add(i);
                }
                return list;
            }

            IReadOnlyList<int> Targets(string anchor)
            {
                for (var i = 0; i < members.Length; i++)
                {
                    if (string.Equals(members[i].Id, anchor, StringComparison.Ordinal)) return [i];
                }
                return InSet(anchor);
            }

            var edges = new List<(int From, int To)>();
            for (var i = 0; i < members.Length; i++)
            {
                AddEdges(edges, i, members[i].Before, members[i].After, Targets);
            }
            foreach (var set in sets.Values)
            {
                foreach (var memberIdx in InSet(set.Id))
                {
                    AddEdges(edges, memberIdx, set.Before, set.After, Targets);
                }
            }
            edges.RemoveAll(static edge => edge.From == edge.To);

            var (order, stuck) = Linearize(members.Length, edges);
            if (stuck.Count > 0)
            {
                var stuckIds = stuck.Select(i => members[i].Id).ToArray();
                var plugins = stuck.Select(i => members[i].Plugin).Distinct(StringComparer.Ordinal).ToArray();
                issues.Add(CycleIssue(ScheduleDefinition.Kind.Id, $"Schedule \"{schedId}\"", stuckIds, plugins, schedId));
                continue;
            }

            var memberPos = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < members.Length; i++) memberPos[members[i].Id] = i;

            var frozen = new FrozenSystem[order.Count];
            for (var k = 0; k < order.Count; k++)
            {
                var entry = members[order[k]];
                var access = SystemAccess.Of(entry.Value);
                if (string.Equals(schedId, CoreSchedules.Extract, StringComparison.Ordinal))
                {
                    access = access with { Pinned = true };
                }
                var enabled = entry.Enabled && SetsOf(entry).All(s => !sets.TryGetValue(s, out var se) || se.Enabled);
                var edit = entry.Value.Edit ?? schedEntry.Value.Edit ?? EditPolicy.Run;
                frozen[k] = new FrozenSystem(entry, enabled, access, edit);
            }

            var reach = ComputeReachability(members.Length, edges);
            var conflicts = new List<(string, string)>();
            var ambiguities = new List<(string, string)>();
            for (var i = 0; i < frozen.Length; i++)
            {
                var a = frozen[i];
                if (!a.Enabled) continue;
                for (var j = i + 1; j < frozen.Length; j++)
                {
                    var b = frozen[j];
                    if (!b.Enabled || !a.Access.ConflictsWith(b.Access)) continue;
                    var pair = (a.Entry.Id, b.Entry.Id);
                    conflicts.Add(pair);
                    var ia = memberPos[a.Entry.Id];
                    var ib = memberPos[b.Entry.Id];
                    if (!reach[ia].Contains(ib) && !reach[ib].Contains(ia))
                    {
                        ambiguities.Add(pair);
                    }
                }
            }

            if (ambiguity == AmbiguityPolicy.Error)
            {
                foreach (var (aId, bId) in ambiguities)
                {
                    var pA = members[memberPos[aId]].Plugin;
                    var pB = members[memberPos[bId]].Plugin;
                    issues.Add(new BuildIssue(
                        "schedule/ambiguity",
                        $"Systems \"{aId}\" and \"{bId}\" in Schedule \"{schedId}\" conflict and are ordered only by registration order.",
                        pA,
                        aId,
                        SystemDefinition.Kind.Id,
                        [pA, pB],
                        "Order one before the other with before or after."));
                }
            }

            frozenSchedules.Add(new FrozenSchedule(schedId, frozen));
            reportEntries.Add(new ScheduleReportEntry(
                schedId,
                frozen.Select(fs => new ScheduleSystemReport(
                    fs.Entry.Id,
                    fs.Entry.Plugin,
                    fs.Entry.OverriddenBy,
                    fs.Enabled,
                    SetsOf(fs.Entry),
                    fs.Entry.Before,
                    fs.Entry.After,
                    fs.Access.Read,
                    fs.Access.Write,
                    fs.Access.Exclusive,
                    fs.Access.Pinned,
                    fs.Edit,
                    fs.Entry.Value.ParallelParam is { } split ? string.Join(", ", fs.Entry.Value.Params[split].QuerySpec!.Terms.Select(static term => term.Component.Id)) : null,
                    fs.Entry.Value.SlicePartitions)).ToArray(),
                conflicts,
                ambiguities));
        }

        if (issues.Count > 0) throw new AppBuildError(issues);

        var hash = HashScheduleReport(reportEntries);
        return new BuiltSchedules(frozenSchedules, new ScheduleReport(reportEntries, hash));
    }

    private static string? ValidateSlicing(SystemDefinition s, string? schedule)
    {
        if (s.SlicePartitions.HasValue && (s.ParallelParam is null || s.SlicePartitions.Value < 1))
        {
            return $"System \"{s.Id}\" must specify a sliced Query and a positive integer for its partition count.";
        }
        if (s.ParallelParam is null) return null;
        if (!s.Params.TryGetValue(s.ParallelParam, out var slicedParam) || slicedParam.Kind != SystemParamKind.Query)
        {
            return $"System \"{s.Id}\" is sliced by \"{s.ParallelParam}\", which is not one of its Query parameters.";
        }
        const string rule = "slices may run at once, so it may write only through its Queries, Commands and Messages";
        foreach (var p in s.Params.Values)
        {
            if (p.Kind == SystemParamKind.World)
                return $"Sliced System \"{s.Id}\" takes the World; {rule}.";
            if (p.Kind == SystemParamKind.Resource && p.IsWrite)
                return $"Sliced System \"{s.Id}\" writes Resource \"{p.Resource!.Id}\"; {rule}.";
            if (p.QuerySpec?.Terms.FirstOrDefault(static term => term.Component.IsObject) is { } held)
                return $"System \"{s.Id}\" is parallel, but uses the Component \"{held.Component.Id}\", which holds an object that only the main thread may use.";
            // Some Resources are not thread-safe in a browser alone. A System that reads one runs on the main thread there.
            if (p.Resource is { IsObject: true, ThreadSafe: false } resource && !OperatingSystem.IsBrowser())
                return $"System \"{s.Id}\" is parallel, but reads the Resource \"{resource.Id}\", which only the main thread may use: define it with threadSafe: true when several threads can read it at once, or leave parallel out.";
        }
        if (s.Pinned) return $"System \"{s.Id}\" is parallel, but is pinned to the main thread as well: leave one of the two out.";
        if (schedule == CoreSchedules.Extract) return $"System \"{s.Id}\" is parallel, but is in Schedule \"{schedule}\", where every System runs on the main thread.";
        return null;
    }

    private static void AddEdges(
        List<(int From, int To)> edges,
        int node,
        IReadOnlyList<string> before,
        IReadOnlyList<string> after,
        Func<string, IReadOnlyList<int>> targets)
    {
        foreach (var anchor in before)
        {
            foreach (var t in targets(anchor))
            {
                if (t >= 0) edges.Add((node, t));
            }
        }
        foreach (var anchor in after)
        {
            foreach (var t in targets(anchor))
            {
                if (t >= 0) edges.Add((t, node));
            }
        }
    }

    /// <summary>Kahn topological sort always picking the lowest-index (earliest-registered) ready node.</summary>
    private static (List<int> Order, List<int> Stuck) Linearize(int count, List<(int From, int To)> edges)
    {
        var indegree = new int[count];
        foreach (var (_, to) in edges) indegree[to]++;
        var done = new bool[count];
        var order = new List<int>(count);
        for (;;)
        {
            var next = -1;
            for (var i = 0; i < count; i++)
            {
                if (!done[i] && indegree[i] == 0)
                {
                    next = i;
                    break;
                }
            }
            if (next < 0) break;
            done[next] = true;
            order.Add(next);
            foreach (var (from, to) in edges)
            {
                if (from == next) indegree[to]--;
            }
        }
        var stuck = new List<int>();
        for (var i = 0; i < count; i++)
        {
            if (!done[i]) stuck.Add(i);
        }
        return (order, stuck);
    }

    private static HashSet<int>[] ComputeReachability(int count, List<(int From, int To)> edges)
    {
        var reach = new HashSet<int>[count];
        for (var i = 0; i < count; i++) reach[i] = [];
        void Visit(int root, int cur)
        {
            foreach (var (from, to) in edges)
            {
                if (from == cur && reach[root].Add(to)) Visit(root, to);
            }
        }
        for (var i = 0; i < count; i++) Visit(i, i);
        return reach;
    }

    private static BuildIssue CycleIssue(
        string kind,
        string where,
        IReadOnlyList<string> ids,
        IReadOnlyList<string> plugins,
        string? entryId = null) =>
        new(
            "schedule/cycle",
            $"The order constraints in {where} form a cycle through {string.Join(", ", ids.Select(s => $"\"{s}\""))}.",
            plugins.Count > 0 ? plugins[0] : null,
            entryId ?? ids[0],
            kind,
            plugins,
            "Remove one of the before or after constraints between them.");

    private static string HashScheduleReport(IReadOnlyList<ScheduleReportEntry> schedules)
    {
        var arr = new JsonArray();
        foreach (var s in schedules)
        {
            var sysArr = new JsonArray();
            foreach (var sys in s.Systems)
            {
                var obj = new JsonObject
                {
                    ["id"] = sys.Id,
                    ["plugin"] = sys.Plugin,
                    ["overriddenBy"] = sys.OverriddenBy,
                    ["enabled"] = sys.Enabled,
                    ["sets"] = JsonUtil.StringArray(sys.Sets),
                    ["before"] = JsonUtil.StringArray(sys.Before),
                    ["after"] = JsonUtil.StringArray(sys.After),
                    ["read"] = JsonUtil.StringArray(sys.Read),
                    ["write"] = JsonUtil.StringArray(sys.Write),
                    ["exclusive"] = sys.Exclusive,
                    ["pinned"] = sys.Pinned,
                    ["edit"] = sys.Edit == EditPolicy.Run ? "run" : "skip",
                };
                if (sys.Parallel is not null) obj["parallel"] = sys.Parallel;
                if (sys.SlicePartitions is int sp) obj["slicePartitions"] = sp;
                sysArr.Add((JsonNode)obj);
            }

            static JsonArray PairArray(IReadOnlyList<(string First, string Second)> pairs)
            {
                var pa = new JsonArray();
                foreach (var (a, b) in pairs)
                {
                    var item = new JsonArray();
                    item.Add((JsonNode?)JsonValue.Create(a));
                    item.Add((JsonNode?)JsonValue.Create(b));
                    pa.Add((JsonNode)item);
                }
                return pa;
            }

            arr.Add((JsonNode)new JsonObject
            {
                ["id"] = s.Id,
                ["systems"] = sysArr,
                ["conflicts"] = PairArray(s.Conflicts),
                ["ambiguities"] = PairArray(s.Ambiguities),
            });
        }
        return Fnv1a.Hash64(JsonUtil.ToCompactJson(arr));
    }
}
