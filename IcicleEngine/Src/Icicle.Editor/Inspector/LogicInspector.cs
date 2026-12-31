using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor.Inspector;

public sealed partial class InspectorPanel
{
    private readonly AssetDocuments<LogicGraph> _logic;
    private LogicGraph? _previewGraph;
    private LogicState _previewState;
    private string? _logicNode;
    private LogicOp _addOp = LogicOp.Integer;

    private IReadOnlyList<UiNode> BuildLogic(BuildContext ctx, string path)
    {
        var doc = _logic.At(path);
        if (doc.Doc is not { } graph)
            return doc.Error is null ? [] : [Row(Caption(ctx, "logic-error", doc.Error, verbatim: true))];
        if (!ReferenceEquals(graph, _previewGraph))
        {
            _previewGraph = graph;
            _previewState = default;
        }
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var fields = _options.Fields;
        var node = graph.Nodes.FirstOrDefault(n => n.Id == _logicNode) ?? graph.Nodes.First(n => n.Id == graph.Score);
        var nodes = new List<UiNode>();
        void Save(LogicGraph next) => EditorAsync.Track(_options.Main.Undo.GroupAsync(
            msg => msg.Get(I18nKeys.InspectorLogicEdit), g => doc.CommitAsync(next, g)), "inspector.logic");
        string Named(string word) => InspectorSchema.ValueLabel(LogicGraph.Kind.Id, word, m, out _);
        DropdownOption Option(LogicNode n) => new(n.Id, $"{n.Id} · {Named(n.Op.ToString())}");
        void Choose(string key, string label, string value, IEnumerable<DropdownOption> options, Action<string> apply)
        {
            nodes.Add(fields.Dropdown(ctx, new DropdownFieldSpec(path + "/" + key, label, value, options.ToArray(), e =>
            {
                if (e.Phase == FieldPhase.Cancel) return;
                var next = e.Apply(value);
                if (next != value) apply(next);
            })));
        }

        nodes.Add(Row(Caption(ctx, "logic-state",
            $"{m.Get(I18nKeys.InspectorLogicScore)}  {_previewState.Score}    {m.Get(_previewState.Open ? I18nKeys.InspectorLogicOpen : I18nKeys.InspectorLogicClosed)}")));
        nodes.Add(Row(new UiNode
        {
            Key = "logic-preview",
            Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = 4, AlignItems = AlignItems.Center },
            Children =
            [
                EditorControls.Button(t, new ButtonSpec("logic-step",
                    m.Get(_previewState.Previous ? I18nKeys.InspectorLogicLeave : I18nKeys.InspectorLogicEnter),
                    _ => { _previewState = graph.Evaluate(_previewState, !_previewState.Previous); Invalidate(); }, Icon: IconName.Play)),
                EditorControls.IconButton(t, new IconButtonSpec("logic-reset", IconName.Reset,
                    new UiTooltip(m.Get(I18nKeys.InspectorLogicReset)), OnClick: _ => { _previewState = default; Invalidate(); })),
            ],
        }));
        Choose("score", m.Get(I18nKeys.InspectorLogicScore), graph.Score,
            graph.Nodes.Where(n => n.Type == LogicType.Integer).Select(Option),
            id => Save(new LogicGraph(graph.Nodes, id, graph.Gate)));
        Choose("gate", m.Get(I18nKeys.InspectorLogicGate), graph.Gate,
            graph.Nodes.Where(n => n.Type == LogicType.Boolean).Select(Option),
            id => Save(new LogicGraph(graph.Nodes, graph.Score, id)));
        Choose("node", m.Get(I18nKeys.InspectorLogicNode), node.Id, graph.Nodes.Select(Option),
            id => { _logicNode = id; Invalidate(); });
        if (node.Op == LogicOp.Integer)
        {
            nodes.Add(fields.Number(ctx, new NumberFieldSpec($"{path}/value/{node.Id}", m.Get(I18nKeys.InspectorLogicValue), node.Value, e =>
            {
                if (e.Phase is FieldPhase.Cancel or FieldPhase.Drag) return;
                int value = (int)Math.Clamp(e.Apply(node.Value), int.MinValue, int.MaxValue);
                if (node.Value != value) Save(LogicEditor.Constant(graph, node.Id, value));
            }, new NumberSpec(Integer: true, Min: int.MinValue, Max: int.MaxValue, Step: 1))));
        }
        var blocked = LogicEditor.Downstream(graph, node.Id);
        for (int i = 0; i < node.Inputs.Length; i++)
        {
            int pin = i;
            var type = node.Inputs[i];
            string value = (i == 0 ? node.A : i == 1 ? node.B : node.C)!;
            Choose($"pin/{node.Id}/{i}", $"{(char)('A' + i)} · {Named(type.ToString())}", value,
                graph.Nodes.Where(n => n.Type == type && !blocked.Contains(n.Id)).Select(Option),
                source => Save(LogicEditor.Connect(graph, node.Id, pin, source)));
        }
        if (LogicEditor.CanRemove(graph, node.Id))
            nodes.Add(Row(EditorControls.Button(t, new ButtonSpec("logic-delete", m.Get(I18nKeys.InspectorLogicDelete),
                _ => Save(LogicEditor.Remove(graph, node.Id)), Icon: IconName.Delete))));
        if (graph.Nodes.Count < LogicGraph.MaxNodes)
        {
            Choose("op", m.Get(I18nKeys.InspectorLogicOperation), _addOp.ToString(),
                InspectorSchema.ValueOptions(LogicGraph.Kind.Id, Enum.GetNames<LogicOp>(), m),
                value => { _addOp = Enum.Parse<LogicOp>(value); Invalidate(); });
            nodes.Add(Row(EditorControls.Button(t, new ButtonSpec("logic-add", m.Get(I18nKeys.InspectorLogicAdd), _ =>
            {
                var next = LogicEditor.Add(graph, _addOp);
                _logicNode = next.Nodes[^1].Id;
                Save(next);
            }, Icon: IconName.Add))));
        }
        return nodes;
    }
}
