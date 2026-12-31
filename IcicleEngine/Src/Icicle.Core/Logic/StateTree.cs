using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>What a <see cref="StateTreeCondition"/> asks of a Component, or of one of its fields.</summary>
public enum StateTreeOp
{
    Present,
    Absent,
    Is,
    IsNot,
    Less,
    AtMost,
    Greater,
    AtLeast,

    /// <summary>The Entity or place that the field names is nearer than so many metres.</summary>
    Closer,
    Farther,
}

/// <summary>Something that holds or not for an Entity, read from its Components. A field of a Component that is not there never holds.</summary>
public sealed record StateTreeCondition(string Component, StateTreeOp Op, string? Field = null, JsonNode? Value = null)
{
    public override string ToString() => Op is StateTreeOp.Present or StateTreeOp.Absent
        ? $"{Component} {StateTree.WireName(Op)}"
        : $"{Component}.{Field} {StateTree.WireName(Op)} {(JsonSchemaValidator.TryGetString(Value, out var text) ? text : JsonUtil.ToCompactJson(Value))}";
}

/// <summary>A way out of a state. All of what is given must hold: the event has come, that many seconds have passed in the state, and the conditions.</summary>
public sealed record StateTreeTransition(string To, string? On = null, float? After = null, IReadOnlyList<StateTreeCondition>? When = null)
{
    public IReadOnlyList<StateTreeCondition> When { get; init; } = When ?? [];

    /// <summary>Why it was taken.</summary>
    public string Why => string.Join(", ",
        new[] { On is null ? null : $"on {On}", After is { } s ? $"after {s.ToString(CultureInfo.InvariantCulture)} s" : null }
            .Concat(When.Select(static c => (string?)c.ToString())).OfType<string>());
}

/// <param name="When">All must hold for it to be entered.</param>
/// <param name="Components">What the Entity has while the state is active, by Component name, written as in a Scene.</param>
/// <param name="Set">Fields written when it is entered, of Components that the Entity has anyway.</param>
public sealed record StateTreeState(
    string Name,
    string? Parent = null,
    IReadOnlyList<StateTreeCondition>? When = null,
    IReadOnlyDictionary<string, JsonObject>? Components = null,
    IReadOnlyDictionary<string, JsonObject>? Set = null,
    IReadOnlyList<StateTreeTransition>? Transitions = null)
{
    private static readonly IReadOnlyDictionary<string, JsonObject> None = new Dictionary<string, JsonObject>();
    public IReadOnlyList<StateTreeCondition> When { get; init; } = When ?? [];
    public IReadOnlyDictionary<string, JsonObject> Components { get; init; } = Components ?? None;
    public IReadOnlyDictionary<string, JsonObject> Set { get; init; } = Set ?? None;
    public IReadOnlyList<StateTreeTransition> Transitions { get; init; } = Transitions ?? [];
}

/// <summary>
/// States inside states, of which one and all around it are active. What a state does is give its Entity Components; the Systems
/// for these do the rest.
/// </summary>
public sealed class StateTree
{
    public const string KindId = "icicle.stateTree";
    public const string Format = "icicle.stateTree@1";
    public const int MaxStates = 256;
    public const int MaxDepth = 8;
    /// <summary>In UTF-8, for a longer one does not fit a Message.</summary>
    public const int MaxEventBytes = 32;

    private static readonly string[] OpNames = [.. Enum.GetNames<StateTreeOp>().Select(static n => char.ToLowerInvariant(n[0]) + n[1..])];

    // A state, what it gives and each way out of it have lines of their own.
    private static readonly TomlEmitSchema Layout = new(new JsonObject
    {
        ["properties"] = new JsonObject
        {
            ["states"] = Tables(new JsonObject { ["components"] = new JsonObject(), ["set"] = new JsonObject(), ["transitions"] = Tables([]) }),
            ["transitions"] = Tables([]),
        },
    });

    public static AssetKindDefinition Kind { get; } = AuthoredAsset.Define<StateTree>(
        KindId, AssetSuffixes.StateTree, new("State Tree", "hierarchy", "script"), Parse, static tree => tree.ToJson(),
        resolve: static (tree, ctx) => tree.Plan = new StateTreePlan(tree, ctx), dependencies: static tree => tree.Plan?.Assets ?? [], layout: Layout);

    public StateTree(IReadOnlyList<StateTreeState> states, IReadOnlyList<StateTreeTransition>? transitions = null)
    {
        States = states;
        Transitions = transitions ?? [];
        if (states.Count is 0 or > MaxStates) throw new FormatException($"A State Tree has 1 to {MaxStates} states.");
        var byName = new Dictionary<string, StateTreeState>(StringComparer.Ordinal);
        foreach (var state in states)
        {
            if (string.IsNullOrWhiteSpace(state.Name)) throw new FormatException("a state has no name");
            if (!byName.TryAdd(state.Name, state)) throw new FormatException($"there are two states \"{state.Name}\"");
        }
        foreach (var state in states)
        {
            if (state.Parent is { } parent && !byName.ContainsKey(parent)) throw new FormatException($"state \"{state.Name}\": there is no parent \"{parent}\"");
        }
        foreach (var state in states)
        {
            var depth = 1;
            for (var outer = state; outer.Parent is { } parent; depth++)
            {
                outer = byName[parent];
                if (depth > states.Count) throw new FormatException($"state \"{state.Name}\" is inside itself");
                if (outer.Components.Keys.Intersect(state.Components.Keys).FirstOrDefault() is { } both)
                    throw new FormatException($"states \"{outer.Name}\" and \"{state.Name}\", which is inside it, both give {both}");
            }
            if (depth > MaxDepth) throw new FormatException($"state \"{state.Name}\" is more than {MaxDepth} deep");
            CheckTransitions(state.Transitions, $"state \"{state.Name}\"");
        }
        CheckTransitions(Transitions, "the tree");
        if (Transitions.Any(static t => t.After is not null)) throw new FormatException("a transition of the tree cannot use after, which counts the time in a state");

        void CheckTransitions(IReadOnlyList<StateTreeTransition> list, string of)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var at = $"transition {i + 1} of {of}";
                if (!byName.ContainsKey(list[i].To)) throw new FormatException($"{at}: there is no state \"{list[i].To}\"");
                if (list[i] is { On: null, After: null, When.Count: 0 }) throw new FormatException($"{at}: needs on, after or when");
                if (list[i].After is < 0) throw new FormatException($"{at}: after must not be negative");
            }
        }
    }

    /// <summary>In the order in which they are tried.</summary>
    public IReadOnlyList<StateTreeState> States { get; }

    /// <summary>Those of the tree itself, which can be taken from every state.</summary>
    public IReadOnlyList<StateTreeTransition> Transitions { get; }

    /// <summary>What runs, once it is loaded as an Asset.</summary>
    internal StateTreePlan? Plan { get; private set; }

    public static string WireName(StateTreeOp op) => OpNames[(int)op];

    public static StateTree Parse(JsonObject doc)
    {
        Only(doc, "the tree", "format", "states", "transitions");
        if (Text(doc["format"]) != Format) throw new FormatException($"format must be \"{Format}\"");
        return new StateTree(
            List(doc["states"], "states", static (state, i) =>
            {
                var name = Text(state["name"]) ?? throw new FormatException($"state {i + 1} has no name");
                var of = $"state \"{name}\"";
                Only(state, of, "name", "parent", "when", "components", "set", "transitions");
                return new StateTreeState(
                    name, Text(state["parent"]), Conditions(state["when"], of), Values(state["components"], $"{of}: components"),
                    Values(state["set"], $"{of}: set"), TransitionsOf(state["transitions"], of));
            }),
            TransitionsOf(doc["transitions"], "the tree"));
    }

    /// <summary>What keeps the State Tree of a file from running in an App with <paramref name="registry"/>, as far as the names in it tell.</summary>
    internal static IEnumerable<SceneError> CheckComponents(JsonObject file, IRegistry registry)
    {
        var doc = (JsonObject)file.DeepClone();
        doc.Remove("id");
        StateTree tree;
        try { tree = Parse(doc); }
        catch (FormatException ex) { return [new SceneError(string.Empty, ex.Message)]; }

        static IEnumerable<string> Named(IEnumerable<StateTreeCondition> conditions) => conditions.Select(static c => c.Component);
        var names = tree.States.SelectMany(static s => s.Components.Keys.Concat(s.Set.Keys).Concat(Named(s.When)).Concat(Named(s.Transitions.SelectMany(static t => t.When))))
            .Concat(Named(tree.Transitions.SelectMany(static t => t.When)));
        return CheckComponents(names, registry);
    }

    /// <summary>One problem for each of <paramref name="names"/> that is no Component of <paramref name="registry"/>.</summary>
    internal static IEnumerable<SceneError> CheckComponents(IEnumerable<string> names, IRegistry registry) =>
        names.Distinct(StringComparer.Ordinal)
            .Where(name => registry.GetEntry(ComponentDefinition.Kind, name) is null)
            .Select(name => SceneError.NotRegistered("components", [name], registry, registry.GetEntries(ComponentDefinition.Kind).Select(static c => c.Value.Id)));

    public JsonObject ToJson()
    {
        static JsonArray When(IReadOnlyList<StateTreeCondition> conditions) => [.. conditions.Select(static c =>
        {
            var condition = new JsonObject { ["component"] = c.Component };
            if (c.Field is not null) condition["field"] = c.Field;
            condition["op"] = WireName(c.Op);
            if (c.Value is not null) condition["value"] = c.Value.DeepClone();
            return (JsonNode)condition;
        })];
        static JsonArray Ways(IReadOnlyList<StateTreeTransition> transitions) => [.. transitions.Select(static t =>
        {
            var transition = new JsonObject { ["to"] = t.To };
            if (t.On is not null) transition["on"] = t.On;
            if (t.After is { } after) transition["after"] = ValueCodec.ShortestF32(after);
            if (t.When.Count > 0) transition["when"] = When(t.When);
            return (JsonNode)transition;
        })];
        static JsonObject Tables(IReadOnlyDictionary<string, JsonObject> values) =>
            new(values.Select(static v => KeyValuePair.Create(v.Key, (JsonNode?)v.Value.DeepClone())));

        var doc = new JsonObject
        {
            ["format"] = Format,
            ["states"] = new JsonArray([.. States.Select(static s =>
            {
                var state = new JsonObject { ["name"] = s.Name };
                if (s.Parent is not null) state["parent"] = s.Parent;
                if (s.When.Count > 0) state["when"] = When(s.When);
                if (s.Components.Count > 0) state["components"] = Tables(s.Components);
                if (s.Set.Count > 0) state["set"] = Tables(s.Set);
                if (s.Transitions.Count > 0) state["transitions"] = Ways(s.Transitions);
                return (JsonNode)state;
            })]),
        };
        if (Transitions.Count > 0) doc["transitions"] = Ways(Transitions);
        return doc;
    }

    private static JsonObject Tables(JsonObject properties) =>
        new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object", ["properties"] = properties } };

    private static string? Text(JsonNode? node) =>
        node is null ? null : JsonSchemaValidator.TryGetString(node, out var text) ? text : throw new FormatException($"{JsonUtil.ToCompactJson(node)} must be a text");

    private static void Only(JsonObject json, string of, params string[] names)
    {
        foreach (var (name, _) in json)
        {
            if (!names.Contains(name, StringComparer.Ordinal)) throw new FormatException($"{of}: \"{name}\" is not one of {string.Join(", ", names)}");
        }
    }

    private static T[] List<T>(JsonNode? node, string what, Func<JsonObject, int, T> read) => node switch
    {
        null => [],
        JsonArray array => [.. array.Select((item, i) => read(item as JsonObject ?? throw new FormatException($"{what} must be a list of tables"), i))],
        _ => throw new FormatException($"{what} must be a list of tables"),
    };

    private static StateTreeTransition[] TransitionsOf(JsonNode? node, string of) => List(node, $"transitions of {of}", (t, i) =>
    {
        var at = $"transition {i + 1} of {of}";
        Only(t, at, "to", "on", "after", "when");
        var on = Text(t["on"]);
        if (on is not null && Encoding.UTF8.GetByteCount(on) > MaxEventBytes) throw new FormatException($"{at}: \"{on}\" is longer than the {MaxEventBytes} bytes of an event");
        return new StateTreeTransition(
            Text(t["to"]) ?? throw new FormatException($"{at} has no \"to\""), on,
            t["after"] is { } after ? AuthoredAsset.Float(after) : null, Conditions(t["when"], at));
    });

    private static StateTreeCondition[] Conditions(JsonNode? node, string of) => List(node, $"when of {of}", (c, i) =>
    {
        var at = $"condition {i + 1} of {of}";
        Only(c, at, "component", "field", "op", "value");
        var op = Array.IndexOf(OpNames, Text(c["op"]));
        if (op < 0) throw new FormatException($"{at}: op must be one of {string.Join(", ", OpNames)}");
        return new StateTreeCondition(
            Text(c["component"]) ?? throw new FormatException($"{at} names no component"), (StateTreeOp)op, Text(c["field"]), c["value"]?.DeepClone());
    });

    private static Dictionary<string, JsonObject> Values(JsonNode? node, string of)
    {
        var values = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (node is null) return values;
        foreach (var (component, fields) in node as JsonObject ?? throw new FormatException($"{of} must be a table"))
        {
            values.Add(component, (JsonObject)(fields as JsonObject ?? throw new FormatException($"{of}.{component} must be a table")).DeepClone());
        }
        return values;
    }
}

/// <summary>A <see cref="StateTree"/> with the Components it names found and its values read.</summary>
internal sealed class StateTreePlan
{
    internal sealed class Condition(ComponentDefinition component, bool present, Func<World, Entity, ReadOnlySpanReader, bool>? test)
    {
        public bool Holds(World world, Entity entity)
        {
            if (!world.TryLocate(entity, out var archetype, out var chunk, out var row) || !archetype.TryGetSlot(component, out var slot)) return !present;
            if (test is null) return present;
            var column = chunk.GetColumn(slot);
            return test(world, entity, new ReadOnlySpanReader(column.Words, row * column.StrideWords));
        }
    }

    /// <summary>The row of a Component.</summary>
    internal readonly ref struct ReadOnlySpanReader(ReadOnlySpan<uint> words, int row)
    {
        public readonly ReadOnlySpan<uint> Words = words;
        public readonly int Row = row;
    }

    internal sealed record Transition(StateTreeTransition Source, int To, Condition[] When);

    internal sealed class State
    {
        public required StateTreeState Source { get; init; }
        public required uint Id { get; init; }

        /// <summary>The states around it from the outermost, and itself.</summary>
        public int[] Path { get; set; } = [];
        public int[] Children { get; set; } = [];
        public Condition[] When { get; set; } = [];
        /// <summary>With a value for every field, for the Entity may have the Component already.</summary>
        public (ComponentDefinition Component, Dictionary<string, object?> Value)[] Components { get; set; } = [];
        /// <summary>What goes when it is left, unless the rest of the Entity requires it: its Components and what they work out for themselves.</summary>
        public ComponentDefinition[] Leaving { get; set; } = [];
        public (ComponentDefinition Component, Dictionary<string, object?> Fields)[] Set { get; set; } = [];
        public Transition[] Transitions { get; set; } = [];
    }

    private readonly Dictionary<uint, int> _byId = [];
    private readonly HashSet<string> _assets = new(StringComparer.Ordinal);

    public StateTreePlan(StateTree tree, AssetContext ctx)
    {
        Tree = tree;
        Reference = $"{StateTree.KindId}:{ctx.Path}";
        var indices = tree.States.Select(static (s, i) => (s.Name, i)).ToDictionary(StringComparer.Ordinal);
        States = [.. tree.States.Select(static s => new State { Source = s, Id = Fnv1a.Hash32Value(s.Name) })];
        for (var i = 0; i < States.Length; i++)
        {
            var (state, source) = (States[i], States[i].Source);
            // 0 is a tree that has not started.
            if (state.Id == 0 || !_byId.TryAdd(state.Id, i)) throw new FormatException($"state \"{source.Name}\" needs another name: this one has the same hash as another");
            var path = new List<int>();
            for (int? at = i; at is { } s; at = States[s].Source.Parent is { } parent ? indices[parent] : null) path.Insert(0, s);
            state.Path = [.. path];
            state.Children = ChildrenOf(source.Name);
        }
        Roots = ChildrenOf(null);
        for (var i = 0; i < States.Length; i++)
        {
            var (state, source) = (States[i], States[i].Source);
            var of = $"state \"{source.Name}\"";
            state.When = CompileAll(source.When, of);
            state.Set = [.. source.Set.Select(v => (Find(v.Key, of), Values(Find(v.Key, of), v.Value, $"{of}: set.{v.Key}")))];
            state.Transitions = Compile(source.Transitions, of);
        }
        foreach (var state in States)
        {
            var of = $"state \"{state.Source.Name}\"";
            var given = new List<(ComponentDefinition Component, Dictionary<string, object?> Value)>();
            foreach (var (name, json) in state.Source.Components)
            {
                var component = Find(name, of);
                if (component.IsObject || ReferenceEquals(component, StateTreePlugin.Component))
                    throw new FormatException($"{of}: a state cannot give {name}");
                var value = Values(component, json, $"{of}: components.{name}");
                component.Schema.FillDefaults(value);
                given.Add((component, value));
            }
            state.Components = [.. given];
            var components = given.Select(static g => g.Component).Reverse().ToArray();
            state.Leaving = [.. components.Concat(components.SelectMany(ValueCodec.RequiredBy).Where(static c => c.IsDerived)).Distinct()];
        }
        Transitions = Compile(tree.Transitions, "the tree");

        int[] ChildrenOf(string? parent) => [.. tree.States.Select(static (s, i) => (s, i)).Where(c => c.s.Parent == parent).Select(static c => c.i)];

        Transition[] Compile(IReadOnlyList<StateTreeTransition> transitions, string of) =>
            [.. transitions.Select((t, i) => new Transition(t, indices[t.To], CompileAll(t.When, $"transition {i + 1} of {of}")))];

        Condition[] CompileAll(IReadOnlyList<StateTreeCondition> conditions, string of) =>
            [.. conditions.Select((c, i) => CompileOne(c, $"condition {i + 1} of {of}"))];

        ComponentDefinition Find(string name, string of)
        {
            if (ctx.Registry.GetEntry(ComponentDefinition.Kind, name) is { } entry) return entry.Value;
            if (ctx.Registry.OffPluginsOf(name) is [var plugin, ..] off)
                throw new FormatException($"{of}: \"{name}\" is of the Plugin \"{plugin}\", which is not on. {EnginePlugins.HowToTurnOn(off)}");
            var close = RegistryRules.Closest(name, ctx.Registry.GetEntries(ComponentDefinition.Kind).Select(static c => c.Value.Id));
            throw new FormatException($"{of}: there is no Component \"{name}\"{(ctx.Registry.HowToRegister(name) is { } how ? $". {how}" : close.Count > 0 ? $"; did you mean {string.Join(", ", close)}?" : "")}");
        }

        Dictionary<string, object?> Values(ComponentDefinition component, JsonObject json, string at) => ValueCodec.DecodeFields(
            component.Schema, json, at,
            static (node, where) => node is null ? Entity.None : throw new FormatException($"{where}: a file cannot name an Entity"),
            (node, _, _) =>
            {
                if (node is null || !JsonSchemaValidator.TryGetString(node, out var reference) || reference.Length == 0) return 0u;
                _assets.Add(reference);
                return ctx.Load(reference);
            });

        Condition CompileOne(StateTreeCondition source, string at)
        {
            var component = Find(source.Component, at);
            var op = source.Op;
            if (op is StateTreeOp.Present or StateTreeOp.Absent)
            {
                return source is { Field: null, Value: null }
                    ? new Condition(component, op == StateTreeOp.Present, null)
                    : throw new FormatException($"{at}: {StateTree.WireName(op)} takes no field and no value");
            }
            if (source.Field is not { } name) throw new FormatException($"{at}: {StateTree.WireName(op)} needs a field");
            if (source.Value is not { } value) throw new FormatException($"{at}: {StateTree.WireName(op)} needs a value");
            if (component.IsObject || !component.Schema.TryGetField(name, out var found))
                throw new FormatException($"{at}: {component.Id} has no field \"{name}\"");
            return new Condition(component, true, Test(component.Schema, name, found.Field, op, value, at, component)
                ?? throw new FormatException($"{at}: {StateTree.WireName(op)} does not work on {component.Id}.{name}"));
        }

        Func<World, Entity, ReadOnlySpanReader, bool>? Test(
            ComponentSchema schema, string name, FieldSchema field, StateTreeOp op, JsonNode value, string at, ComponentDefinition component)
        {
            if (op is StateTreeOp.Closer or StateTreeOp.Farther)
            {
                Func<World, ReadOnlySpanReader, Vector3?> place;
                if (field.IsEntity)
                {
                    var entity = schema.Column<Entity>(name);
                    place = (world, row) => entity.Read(row.Words, row.Row) is var other && world.Alive(other) ? PositionOf(world, other) : null;
                }
                else if (field is { Kind: FieldKind.Vector, ElementCount: 3, Element.Kind: FieldKind.F32 })
                {
                    var point = schema.Column<Vector3>(name);
                    place = (_, row) => point.Read(row.Words, row.Row);
                }
                else
                {
                    return null;
                }
                var metres = AuthoredAsset.Float(value);
                return (world, self, row) => place(world, row) is { } there &&
                    Vector3.Distance(PositionOf(world, self), there) is var distance && (op == StateTreeOp.Closer ? distance < metres : distance > metres);
            }

            Func<ReadOnlySpanReader, double>? number = field.Kind switch
            {
                FieldKind.F32 => schema.Column<float>(name) is var f ? row => f.Read(row.Words, row.Row) : null,
                FieldKind.I32 => schema.Column<int>(name) is var i ? row => i.Read(row.Words, row.Row) : null,
                FieldKind.U32 => schema.Column<uint>(name) is var u ? row => u.Read(row.Words, row.Row) : null,
                _ => null,
            };
            if (number is not null)
            {
                // A float is compared as one: 0.1 in the file is 0.1 in the field.
                var to = field.Kind == FieldKind.F32 ? AuthoredAsset.Float(value) : JsonSchemaValidator.TryGetDouble(value, out var d) ? d : throw new FormatException($"{at}: {name} is a number");
                return op switch
                {
                    StateTreeOp.Is => (_, _, row) => number(row) == to,
                    StateTreeOp.IsNot => (_, _, row) => number(row) != to,
                    StateTreeOp.Less => (_, _, row) => number(row) < to,
                    StateTreeOp.AtMost => (_, _, row) => number(row) <= to,
                    StateTreeOp.Greater => (_, _, row) => number(row) > to,
                    _ => (_, _, row) => number(row) >= to,
                };
            }
            if (op is not (StateTreeOp.Is or StateTreeOp.IsNot) || field.Kind is not (FieldKind.Bool or FieldKind.Enum or FieldKind.FixedString)) return null;
            var words = new uint[schema.StrideWords];
            field.Write(words, 0, Values(component, new JsonObject { [name] = value.DeepClone() }, at)[name]!);
            var (offset, wanted) = (schema.GetField(name).WordOffset, words[..field.WordCount]);
            return (_, _, row) => row.Words.Slice(row.Row + offset, wanted.Length).SequenceEqual(wanted) == (op == StateTreeOp.Is);
        }
    }

    public StateTree Tree { get; }
    public string Reference { get; }
    public State[] States { get; }
    public int[] Roots { get; }
    public Transition[] Transitions { get; }
    public IEnumerable<string> Assets => _assets;

    /// <summary>The state of that <see cref="State.Id"/>, or -1 when there is none, as before the start or after the file was changed.</summary>
    public int IndexOf(uint id) => _byId.GetValueOrDefault(id, -1);

    private static Vector3 PositionOf(World world, Entity entity)
    {
        var matrix = world.TryLocate(entity, out var archetype, out var chunk, out var row) && archetype.TryGetSlot(CoreComponents.GlobalTransform, out var slot)
            ? TransformMath.CurrentGlobalMatrix(world, entity, chunk.GetColumn(slot).Floats.Slice(row * chunk.GetColumn(slot).StrideWords, 12))
            : TransformMath.CurrentGlobalMatrix(world, entity);
        return new Vector3(matrix[3], matrix[7], matrix[11]);
    }

    /// <summary>
    /// The first state from <paramref name="target"/> inwards that can be entered and has none inside, or -1. From the start when there is
    /// no target. The first <paramref name="stay"/> states around the target are active already.
    /// </summary>
    public int Select(World world, Entity entity, int target, int stay)
    {
        if (target < 0) return First(Roots);
        foreach (var state in States[target].Path.AsSpan(stay))
        {
            if (!Holds(world, entity, States[state].When)) return -1;
        }
        return Inside(target);

        int Inside(int state) => States[state].Children is { Length: > 0 } children ? First(children) : state;

        int First(int[] states)
        {
            foreach (var state in states)
            {
                if (Holds(world, entity, States[state].When) && Inside(state) is >= 0 and var leaf) return leaf;
            }
            return -1;
        }
    }

    /// <summary>
    /// The first transition that can be taken, from the innermost active state outwards, or false. <paramref name="stay"/> is how many of
    /// the active states stay so.
    /// </summary>
    public bool Next(World world, Entity entity, int leaf, ReadOnlySpan<float> seconds, List<string>? events, out Transition taken, out int to, out int stay)
    {
        var path = States[leaf].Path;
        for (var depth = path.Length - 1; depth >= -1; depth--)
        {
            foreach (var transition in depth < 0 ? Transitions : States[path[depth]].Transitions)
            {
                var source = transition.Source;
                if (source.On is { } name && events?.Contains(name) != true) continue;
                if (source.After is { } after && seconds[depth] < after) continue;
                var target = States[transition.To].Path;
                stay = 0;
                while (stay < target.Length - 1 && stay < path.Length && target[stay] == path[stay]) stay++;
                // Only from inside does a state that is active start over.
                if (stay == target.Length - 1 && stay < path.Length && path[stay] == transition.To && depth < stay) continue;
                if (!Holds(world, entity, transition.When)) continue;
                to = Select(world, entity, transition.To, stay);
                if (to < 0) continue;
                taken = transition;
                return true;
            }
        }
        (taken, to, stay) = (null!, -1, 0);
        return false;
    }

    private static bool Holds(World world, Entity entity, Condition[] conditions)
    {
        foreach (var condition in conditions)
        {
            if (!condition.Holds(world, entity)) return false;
        }
        return true;
    }
}
