using System.Text.Json.Nodes;

namespace Icicle.Core;

public enum LogicOp { Inside, Entered, Open, Score, Integer, Add, AtLeast, And, Or, Select }
public enum LogicType { Integer, Boolean }
public readonly record struct LogicState(int Score, bool Previous, bool Open);

/// <summary>A named output connected to zero to three input nodes by stable id.</summary>
public sealed record LogicNode(string Id, LogicOp Op, string? A = null, string? B = null, string? C = null, int Value = 0)
{
    public LogicType Type => Op is LogicOp.Integer or LogicOp.Score or LogicOp.Add or LogicOp.Select
        ? LogicType.Integer : LogicType.Boolean;

    public ReadOnlySpan<LogicType> Inputs => Op switch
    {
        LogicOp.Add or LogicOp.AtLeast => [LogicType.Integer, LogicType.Integer],
        LogicOp.And or LogicOp.Or => [LogicType.Boolean, LogicType.Boolean],
        LogicOp.Select => [LogicType.Boolean, LogicType.Integer, LogicType.Integer],
        _ => [],
    };
}

/// <summary>Typed, acyclic game rules. Validation and execution share the same plan in Edit, Play and AOT.</summary>
public sealed class LogicGraph
{
    public const int MaxNodes = 256;
    private readonly record struct Instruction(LogicOp Op, int Value, int A, int B, int C);
    private readonly Instruction[] _instructions;
    private readonly int _score;
    private readonly int _gate;
    public IReadOnlyList<LogicNode> Nodes { get; }
    public string Score => Nodes[_score].Id;
    public string Gate => Nodes[_gate].Id;
    public static AssetKindDefinition Kind { get; } = AuthoredAsset.Define<LogicGraph>(
        "icicle.logicGraph", AssetSuffixes.Logic, new("Logic Graph", "graph", "script"), Parse, static graph => graph.ToJson());

    public LogicGraph(IReadOnlyList<LogicNode> nodes, string score, string gate)
    {
        if (nodes.Count is 0 or > MaxNodes) throw new FormatException($"Expected 1 to {MaxNodes} logic nodes.");
        var symbols = new Dictionary<string, LogicNode>(StringComparer.Ordinal);
        foreach (var n in nodes)
            if (string.IsNullOrWhiteSpace(n.Id) || !Enum.IsDefined(n.Op) || !symbols.TryAdd(n.Id, n))
                throw new FormatException($"Invalid or duplicate logic node '{n.Id}'.");
        var ordered = new List<LogicNode>();
        var program = new List<Instruction>();
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        int Visit(LogicNode node)
        {
            if (indices.TryGetValue(node.Id, out int visited))
                return visited >= 0 ? visited : throw new FormatException($"Logic cycle at node '{node.Id}'.");
            indices[node.Id] = -1;
            int Pin(int index, string? source)
            {
                string path = $"{node.Id}.{(char)('A' + index)}";
                if (index >= node.Inputs.Length)
                    return source is null ? 0 : throw new FormatException($"Unexpected input '{path}'.");
                if (source is null || !symbols.TryGetValue(source, out var linked))
                    throw new FormatException($"Unknown input '{source}' at '{path}'.");
                if (linked.Type != node.Inputs[index])
                    throw new FormatException($"Input '{path}' needs {node.Inputs[index]}, got {linked.Type} from '{source}'.");
                return Visit(linked);
            }

            var operation = new Instruction(node.Op, node.Value, Pin(0, node.A), Pin(1, node.B), Pin(2, node.C));
            int position = ordered.Count;
            ordered.Add(node);
            program.Add(operation);
            indices[node.Id] = position;
            return position;
        }
        foreach (var node in nodes) Visit(node);
        int Output(string name, LogicType type) =>
            symbols.TryGetValue(name, out var node) && node.Type == type ? indices[name] :
                throw new FormatException($"Logic output '{name}' must be {type}.");
        _score = Output(score, LogicType.Integer);
        _gate = Output(gate, LogicType.Boolean);
        Nodes = ordered.AsReadOnly();
        _instructions = program.ToArray();
    }

    public LogicState Evaluate(LogicState state, bool inside, int budget = MaxNodes)
    {
        if (_instructions.Length > budget) throw new InvalidOperationException("Logic graph exceeded the node budget.");
        Span<int> values = stackalloc int[_instructions.Length];
        for (int i = 0; i < _instructions.Length; i++)
        {
            var op = _instructions[i];
            values[i] = op.Op switch
            {
                LogicOp.Inside => inside ? 1 : 0,
                LogicOp.Entered => inside && !state.Previous ? 1 : 0,
                LogicOp.Open => state.Open ? 1 : 0,
                LogicOp.Score => state.Score,
                LogicOp.Integer => op.Value,
                LogicOp.Add => unchecked(values[op.A] + values[op.B]),
                LogicOp.AtLeast => values[op.A] >= values[op.B] ? 1 : 0,
                LogicOp.And => values[op.A] & values[op.B],
                LogicOp.Or => values[op.A] | values[op.B],
                LogicOp.Select => values[op.A] != 0 ? values[op.B] : values[op.C],
                _ => throw new InvalidOperationException(),
            };
        }
        return new(values[_score], inside, values[_gate] != 0);
    }

    public static LogicGraph ScoringGate(int threshold) => new(
    [
        new("enter", LogicOp.Entered), new("score", LogicOp.Score), new("one", LogicOp.Integer, Value: 1),
        new("add", LogicOp.Add, "score", "one"), new("next", LogicOp.Select, "enter", "add", "score"),
        new("threshold", LogicOp.Integer, Value: threshold), new("open", LogicOp.AtLeast, "next", "threshold"),
    ], "next", "open");

    public JsonObject ToJson()
    {
        var nodes = new JsonArray();
        foreach (var node in Nodes)
        {
            var entry = new JsonObject { ["id"] = node.Id, ["op"] = node.Op.ToString() };
            if (node.Op == LogicOp.Integer) entry["value"] = node.Value;
            if (node.A is not null) entry["a"] = node.A;
            if (node.B is not null) entry["b"] = node.B;
            if (node.C is not null) entry["c"] = node.C;
            nodes.Add((JsonNode)entry);
        }
        return new JsonObject { ["format"] = "icicle.logic@1", ["score"] = Score, ["gate"] = Gate, ["nodes"] = nodes };
    }

    public static LogicGraph Parse(JsonObject doc)
    {
        if ((string?)doc["format"] != "icicle.logic@1" || doc["nodes"] is not JsonArray entries ||
            entries.Count > MaxNodes || (string?)doc["score"] is not { } score || (string?)doc["gate"] is not { } gate)
            throw new FormatException("Invalid Logic Graph.");
        var nodes = new List<LogicNode>();
        foreach (var entry in entries)
        {
            if (entry is not JsonObject n || (string?)n["id"] is not { } id ||
                (string?)n["op"] is not { } name || !Enum.TryParse<LogicOp>(name, out var op) || name != op.ToString())
                throw new FormatException($"Invalid logic node {nodes.Count}.");
            nodes.Add(new(id, op, (string?)n["a"], (string?)n["b"], (string?)n["c"],
                op == LogicOp.Integer ? AuthoredAsset.Int(n["value"]) : 0));
        }
        return new(nodes, score, gate);
    }
}
