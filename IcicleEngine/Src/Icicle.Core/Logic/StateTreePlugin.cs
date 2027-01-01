using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>For how many seconds each active state has been, outermost first.</summary>
[InlineArray(StateTree.MaxDepth)]
public struct StateTreeSeconds
{
    private float _first;
}

/// <summary>Runs a State Tree on this Entity: its active states give the Entity the Components that make it act.</summary>
[IcicleComponent("icicle.StateTree", Icon = "hierarchy")]
public partial struct StateTreeAgent
{
    /// <summary>The State Tree to run. A different one starts from its beginning, while a changed file goes on in the same state.</summary>
    [IcicleField(AssetKind = StateTree.KindId)]
    public AssetHandle Tree;

    /// <summary>Off, the tree stands still: its states and what they gave stay, their time does not pass, and events are lost.</summary>
    public bool Enabled = true;
    /// <summary>The innermost active state, as the hash of its name; 0 before the tree has started. The engine writes it, and a Scene keeps it.</summary>
    public uint State;
    /// <summary>For how many seconds each active state has been active, outermost first. The engine writes it, and a Scene keeps it.</summary>
    public StateTreeSeconds Seconds;
}

/// <summary>Something that happened to an Entity, for its tree to act on. One that no transition waits for now is forgotten.</summary>
[IcicleMessage("icicle.StateTreeEvent")]
public partial struct StateTreeEvent
{
    /// <summary>The Entity whose State Tree gets the event.</summary>
    public Entity Entity;
    /// <summary>Name of the event, which a transition waits for with <c>on</c>; at most 32 bytes.</summary>
    public FixedString32 Name;
}

/// <summary>Runs the <see cref="StateTree"/> of every Entity that has one.</summary>
public static class StateTreePlugin
{
    /// <summary>
    /// The System of <see cref="CoreSchedules.Update"/> that moves every State Tree on: what the trees look at is written before
    /// it, and what they decide is read after it.
    /// </summary>
    public const string StepSystemId = "icicle.stateTree.step";

    public static ComponentDefinition<StateTreeAgent> Component => StateTreeAgent.Definition;

    public static MessageDefinition<StateTreeEvent> Event => StateTreeEvent.Definition;

    private static readonly ResourceDefinition<StateTreeRunner> Runner =
        ResourceDefinition.DefineObject<StateTreeRunner>("icicle.StateTrees", state: false);

    private static readonly SystemDefinition Step = SystemDefinition.Define(
        StepSystemId,
        on: CoreSchedules.Update,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["events"] = SystemParam.ReadMessages(Event),
        },
        run: static ctx => ctx.World.GetObjectResource(Runner)!.Step(ctx.World, ctx.Resource<TimeData>("time"), ctx.MessagesReader("events")));

    private static readonly InspectionMethodDefinition StateMethod = InspectionMethodDefinition.DefineSync(
        "ai.state_tree",
        "Tells which states of an Entity's State Tree are active, outermost first and for how many seconds, and its last transitions with what caused them.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema }, ["entity"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var entity = p.Entity(world, "entity");
            var runner = world.GetObjectResource(Runner)!;
            var (plan, leaf, seconds) = StateTreeRunner.Read(world, entity)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Entity {entity} has no {Component.Id}.", path: "entity");
            return new JsonObject
            {
                ["tree"] = plan?.Reference,
                ["active"] = new JsonArray([.. (leaf < 0 ? [] : plan!.States[leaf].Path).Select((state, i) => (JsonNode)new JsonObject
                {
                    ["name"] = plan!.States[state].Source.Name,
                    ["seconds"] = Math.Round(seconds[i], 3),
                })]),
                ["recent"] = new JsonArray([.. runner.Recent(entity).Select(static t => (JsonNode)new JsonObject
                {
                    ["step"] = t.Step, ["from"] = t.From, ["to"] = t.To, ["why"] = t.Why,
                })]),
            };
        });

    private static readonly InspectionMethodDefinition SendMethod = InspectionMethodDefinition.DefineSync(
        "ai.send_event",
        "Sends an event to an Entity's State Tree, which acts on it in the next Step.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema, ["event"] = JsonSchemaValidator.StringSchema() }, ["entity", "event"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            ctx.App.History?.RequirePresent();
            var world = ctx.App.World;
            world.Messages.Write(Event, new Dictionary<string, object?> { ["entity"] = p.Entity(world, "entity"), ["name"] = p.String("event") });
            ctx.App.History?.Missed("call", "ai.send_event");
            return new JsonObject();
        });

    /// <summary>Runs State Trees; a Project turns it on with <c>[plugins."icicle.stateTree"]</c> in <c>project.icicle</c>.</summary>
    public static PluginDefinition Instance { get; } = new(
        "icicle.stateTree",
        icon: "hierarchy",
        requires: [TransformPlugin.Instance],
        register: [StateTree.Kind, Component, Event, Runner, Step, StateMethod, SendMethod],
        startSync: static (ctx, _) => ctx.World.InsertObjectResource(Runner, new StateTreeRunner()));

    /// <summary>The names of the active states of <paramref name="entity"/>, outermost first; none before its tree has started.</summary>
    public static IReadOnlyList<string> ActiveStates(World world, Entity entity) =>
        StateTreeRunner.Read(world, entity) is var (plan, leaf, _) && leaf >= 0 ? [.. plan!.States[leaf].Path.Select(s => plan.States[s].Source.Name)] : [];
}

/// <summary>A change of state that happened. <paramref name="From"/> is null for the start.</summary>
internal readonly record struct StateTreeTrace(Entity Entity, uint Step, string? From, string To, string Why);

internal sealed class StateTreeRunner : IGoesBack
{
    /// <summary>More than a tree that makes sense takes in one Step.</summary>
    private const int MaxTransitions = 16;
    private const int MaxTraces = 256;

    private static readonly ColumnField<uint> TreeField = StateTreePlugin.Component.Schema.Column<uint>("tree");
    private static readonly ColumnField<bool> EnabledField = StateTreePlugin.Component.Schema.Column<bool>("enabled");
    private static readonly ColumnField<uint> StateField = StateTreePlugin.Component.Schema.Column<uint>("state");
    private static readonly int SecondsAt = StateTreePlugin.Component.Schema.UnmaskedOffset("seconds");

    private readonly Dictionary<Entity, List<string>> _events = [];
    private readonly List<(Entity Entity, StateTreePlan Plan)> _moving = [];
    private Queue<StateTreeTrace> _traces = new(MaxTraces);
    private readonly List<ComponentDefinition> _leaving = [];
    /// <summary>By the index of an Entity: the plan that gave it what its active states give, which is another one after the file or the tree was changed.</summary>
    private (Entity Entity, StateTreePlan Plan)[] _plans = [];
    /// <summary>What an image has of <see cref="_plans"/> and of <see cref="_traces"/>, each null once they have changed.</summary>
    private ((Entity Entity, StateTreePlan Plan)[]? Plans, StateTreeTrace[]? Traces) _image;

    object IGoesBack.Capture() => _image = (_image.Plans ?? [.. _plans], _image.Traces ?? [.. _traces]);

    void IGoesBack.GoBack(object image)
    {
        _image = (((Entity, StateTreePlan)[], StateTreeTrace[]))image;
        (_plans, _traces) = ([.. _image.Plans!], new(_image.Traces!));
    }

    private static Span<float> SecondsOf(ColumnView column, int row) => column.Floats.Slice(row * column.StrideWords + SecondsAt, StateTree.MaxDepth);

    /// <summary>Null for an Entity without a tree. The plan is null while its Asset is not loaded, and the leaf is -1 before it starts.</summary>
    public static (StateTreePlan? Plan, int Leaf, float[] Seconds)? Read(World world, Entity entity)
    {
        if (!world.TryLocate(entity, out var archetype, out var chunk, out var row) || !archetype.TryGetSlot(StateTreePlugin.Component, out var slot)) return null;
        var column = chunk.GetColumn(slot);
        var plan = AssetStore.Of(world)?.GetData<StateTree>(column.Get(TreeField, row))?.Plan;
        return (plan, plan?.IndexOf(column.Get(StateField, row)) ?? -1, SecondsOf(column, row).ToArray());
    }

    public IEnumerable<StateTreeTrace> Recent(Entity entity) => _traces.Where(t => t.Entity == entity);

    public void Step(World world, TimeData time, MessageReader events)
    {
        _events.Clear();
        foreach (var record in events.Read())
        {
            ref var of = ref CollectionsMarshal.GetValueRefOrAddDefault(_events, (Entity)record["entity"]!, out _);
            (of ??= []).Add((string)record["name"]!);
        }

        // Most stay where they are, so only those that do not are taken out of their rows.
        var assets = AssetStore.Of(world)!;
        _moving.Clear();
        world.Query(new QuerySpec([QueryTerm.Write(StateTreePlugin.Component)])).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(StateTreePlugin.Component, out var column)) return;
            var entities = chunk.Entities;
            for (var row = from; row < to; row++)
            {
                if (!column.Get(EnabledField, row) || assets.GetData<StateTree>(column.Get(TreeField, row))?.Plan is not { } plan) continue;
                var leaf = plan.IndexOf(column.Get(StateField, row));
                if (leaf >= 0 && ReferenceEquals(PlanOf(entities[row]) ?? SetPlan(entities[row], plan), plan))
                {
                    var seconds = SecondsOf(column, row);
                    for (var i = 0; i < plan.States[leaf].Path.Length; i++) seconds[i] += time.Dt;
                    if (!plan.Next(world, entities[row], leaf, seconds, _events.GetValueOrDefault(entities[row]), out _, out _, out _)) continue;
                }
                _moving.Add((entities[row], plan));
            }
        });
        foreach (var (entity, plan) in _moving) Move(world, entity, plan, time.Frame);
    }

    /// <summary>Null when there is none yet, as after a saved Scene was loaded.</summary>
    private StateTreePlan? PlanOf(Entity entity) =>
        entity.Index < _plans.Length && _plans[entity.Index] is var of && of.Entity == entity ? of.Plan : null;

    private StateTreePlan SetPlan(Entity entity, StateTreePlan plan)
    {
        if (entity.Index >= _plans.Length) Array.Resize(ref _plans, Math.Max((int)entity.Index + 1, _plans.Length * 2));
        _plans[entity.Index] = (entity, plan);
        _image.Plans = null;
        return plan;
    }

    private void Move(World world, Entity entity, StateTreePlan plan, uint step)
    {
        var (archetype, chunk, row) = world.LocateOrThrow(entity);
        var column = chunk.GetColumn(archetype.GetSlot(StateTreePlugin.Component));
        var (id, seconds) = (column.Get(StateField, row), SecondsOf(column, row).ToArray());
        var events = _events.GetValueOrDefault(entity);
        var leaf = plan.IndexOf(id);

        var by = PlanOf(entity);
        if (leaf < 0 || !ReferenceEquals(by, plan))
        {
            var before = by is null ? null : by.IndexOf(id) is >= 0 and var was ? by.States[was] : null;
            if (before is not null) Leave(world, entity, by!, before.Path);
            // A changed file goes on in the same state, another tree starts from its beginning.
            leaf = leaf >= 0 && by!.Reference == plan.Reference ? plan.Select(world, entity, leaf, 0) : -1;
            if (leaf < 0) leaf = plan.Select(world, entity, -1, 0);
            SetPlan(entity, plan);
            if (leaf >= 0) Trace(before?.Source.Name, leaf, before is null ? "it started" : "its tree was changed");
            Enter(leaf, 0);
            // Nothing can be entered yet.
            if (leaf < 0) return;
        }
        for (var n = 0; plan.Next(world, entity, leaf, seconds, events, out var taken, out var to, out var stay); n++)
        {
            if (n == MaxTransitions)
            {
                throw new InvalidOperationException(
                    $"The State Tree of Entity {entity} does not settle: after {MaxTransitions} transitions in one Step it goes from \"{Name(leaf)}\" to \"{Name(to)}\".");
            }
            if (taken.Source.On is { } used) events!.Remove(used);
            Trace(Name(leaf), to, taken.Source.Why);
            Leave(world, entity, plan, plan.States[leaf].Path.AsSpan(stay));
            Enter(to, stay);
            leaf = to;
        }

        string Name(int state) => plan.States[state].Source.Name;

        // The first of the states around it are active already.
        void Enter(int state, int stay)
        {
            foreach (var each in state < 0 ? [] : plan.States[state].Path.AsSpan(stay))
            {
                foreach (var (component, value) in plan.States[each].Components) world.Insert(entity, component, value);
                foreach (var (component, fields) in plan.States[each].Set)
                {
                    if (!world.LocateOrThrow(entity).Archetype.Has(component))
                        throw new InvalidOperationException($"State \"{Name(each)}\" sets {component.Id}, which Entity {entity} does not have.");
                    world.Insert(entity, component, fields);
                }
            }
            seconds.AsSpan(stay).Clear();
            var (archetype, chunk, row) = world.LocateOrThrow(entity);
            var column = chunk.GetColumn(archetype.GetSlot(StateTreePlugin.Component));
            column.Set(StateField, row, state < 0 ? 0 : plan.States[state].Id);
            seconds.CopyTo(SecondsOf(column, row));
        }

        void Trace(string? from, int to, string why)
        {
            _image.Traces = null;
            if (_traces.Count == MaxTraces) _traces.Dequeue();
            _traces.Enqueue(new StateTreeTrace(entity, step, from, Name(to), why));
        }
    }

    private void Leave(World world, Entity entity, StateTreePlan plan, ReadOnlySpan<int> states)
    {
        _leaving.Clear();
        for (var i = states.Length - 1; i >= 0; i--) _leaving.AddRange(plan.States[states[i]].Leaving);
        world.RemoveUnrequired(entity, _leaving);
    }
}
