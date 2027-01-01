using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;

namespace Icicle.Editor.Inspector;

/// <summary>Edits only produce graphs that pass the runtime's complete type and cycle checks.</summary>
public static class LogicEditor
{
    public static AssetDocuments<LogicGraph> Documents(AssetCatalogue assets, Action<EditorToast> toast, Action rebuild) =>
        new(new(assets, LogicGraph.Kind.Id, AssetSuffixes.Logic,
            static (_, json) => Task.FromResult(LogicGraph.Parse(json ?? throw new FormatException("Missing Logic Graph."))),
            Paths.BaseName, static graph => graph.ToJson(), toast, rebuild));

    private static LogicGraph Change(LogicGraph graph, string id, Func<LogicNode, LogicNode> change)
    {
        var list = graph.Nodes.ToArray();
        int at = Array.FindIndex(list, node => node.Id == id);
        if (at < 0) throw new FormatException($"Unknown logic node '{id}'.");
        list[at] = change(list[at]);
        return new LogicGraph(list, graph.Score, graph.Gate);
    }

    public static LogicGraph Connect(LogicGraph graph, string id, int pin, string source) =>
        Change(graph, id, node => pin switch
        {
            0 => node with { A = source },
            1 => node with { B = source },
            2 => node with { C = source },
            _ => throw new ArgumentOutOfRangeException(nameof(pin)),
        });

    public static LogicGraph Constant(LogicGraph graph, string id, int value) =>
        Change(graph, id, node => node.Op == LogicOp.Integer ? node with { Value = value }
            : throw new FormatException($"'{id}' is not a constant."));

    public static LogicGraph Add(LogicGraph graph, LogicOp op)
    {
        var names = graph.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        int suffix = 1;
        while (names.Contains($"node{suffix}")) suffix++;
        var node = new LogicNode($"node{suffix}", op);
        string? Pin(int i) => i >= node.Inputs.Length ? null :
            node.Inputs[i] == LogicType.Integer ? graph.Score : graph.Gate;
        node = node with { A = Pin(0), B = Pin(1), C = Pin(2) };
        return new LogicGraph([.. graph.Nodes, node], graph.Score, graph.Gate);
    }

    public static bool CanRemove(LogicGraph graph, string id) => graph.Score != id && graph.Gate != id &&
        graph.Nodes.Any(n => n.Id == id) && !graph.Nodes.Any(n => n.A == id || n.B == id || n.C == id);

    public static LogicGraph Remove(LogicGraph graph, string id) => CanRemove(graph, id)
        ? new LogicGraph(graph.Nodes.Where(n => n.Id != id).ToArray(), graph.Score, graph.Gate)
        : throw new FormatException($"Cannot remove logic node '{id}'.");

    public static IReadOnlySet<string> Downstream(LogicGraph graph, string id)
    {
        var blocked = new HashSet<string>(StringComparer.Ordinal) { id };
        foreach (var node in graph.Nodes)
            if ((node.A != null && blocked.Contains(node.A)) || (node.B != null && blocked.Contains(node.B)) ||
                (node.C != null && blocked.Contains(node.C))) blocked.Add(node.Id);
        return blocked;
    }
}
