using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;

namespace Icicle.Editor.Inspector;

public sealed partial class InspectorPanel
{
    private const string StateTreeComponent = "icicle.StateTree";

    /// <summary>What a state changes or a condition asks: a Component, or one of its fields.</summary>
    private sealed record StateTreeSubject(string Component, SchemaField? Field);

    private readonly AssetDocuments<StateTree> _stateTrees;
    private (StateTree? Of, JsonObject? Json) _stateTreeJson;
    private string? _state;
    /// <summary>What <c>ai.state_tree</c> answers for the one selected Entity.</summary>
    private JsonObject? _stateTreeNow;

    private JsonObject? StateTreeJson(string path)
    {
        var tree = _stateTrees.At(path).Doc;
        if (!ReferenceEquals(tree, _stateTreeJson.Of)) _stateTreeJson = (tree, tree?.ToJson());
        return _stateTreeJson.Json;
    }

    /// <summary>The tree with an array field that the file leaves out written in full, for one of its elements is about to change.</summary>
    private JsonObject WithWholeArray(JsonObject tree, string[] path)
    {
        // states, which, components or set, Component, field, element
        if (path is not ["states", _, _, var component, var field, _, ..] || GetIn(tree, path.AsSpan(0, 5)) is not null) return tree;
        var whole = InspectorSchema.FieldsOf(_componentSchemas![component]).First(f => f.Key == field);
        return (JsonObject)SetIn(tree, path.AsSpan(0, 5), Default(whole))!;

        static JsonNode? Default(SchemaField f) => f.Default?.DeepClone() ?? (f.Shape is not GroupFieldShape group ? null
            : group.Fields is [{ Key: "0" }, ..] ? new JsonArray([.. group.Fields.Select(Default)])
            : new JsonObject(group.Fields.Select(static g => KeyValuePair.Create(g.Key, Default(g)))));
    }

    private void ChangeStateTree(string path, Func<StateTree, StateTree> change)
    {
        var doc = _stateTrees.At(path);
        if (!doc.HasFile || doc.File is not { } tree) return;
        static string Label(MessageCatalog m) => m.Get(I18nKeys.InspectorStateTreeEdit);
        StateTree next;
        try
        {
            next = change(tree);
        }
        catch (FormatException ex)
        {
            Context()?.Toast(EditorToast.Failed(Label, ex.Message));
            Invalidate();
            return;
        }
        EditorAsync.Track(_options.Main.Undo.GroupAsync(Label, group => doc.CommitAsync(next, group)), "inspector.state_tree");
    }

    private IReadOnlyList<UiNode> BuildStateTree(BuildContext ctx, string path)
    {
        var doc = _stateTrees.At(path);
        if (doc.Doc is not { } tree)
            return doc.Error is null ? [] : [Body([Row(Caption(ctx, "state-tree-error", doc.Error, verbatim: true))])];
        if (_componentSchemas is null) return [];
        var m = ctx.Messages;
        var state = tree.States.FirstOrDefault(s => s.Name == _state) ?? StateTreeEditor.Rows(tree).First().State;
        var at = tree.States.ToList().IndexOf(state).ToString(CultureInfo.InvariantCulture);
        return
        [
            .. doc.LoadError is not { } error ? (IEnumerable<UiNode>)[] : [Body([Row(new UiNode
            {
                Key = "state-tree-error",
                Style = new UiStyle { Color = ctx.Tokens.Color.Status.Danger },
                Text = new UiText(error, EditorControls.TextStyleOf(ctx.Tokens.Type.Caption), Verbatim: true, Wrap: TextWrap.Word),
            })])],
            BuildCard(ctx, "state-tree:states", m.Get(I18nKeys.InspectorStateTreeStates), IconName.Hierarchy, () => StateRows(ctx, path, tree, state.Name),
                menu: null, titleVerbatim: false),
            BuildCard(ctx, "state-tree:state", state.Name, IconName.Step, () => StateBody(ctx, path, tree, state, at), menu: null),
            BuildCard(ctx, "state-tree:transitions", m.Get(I18nKeys.InspectorStateTreeTransitionsOfAll), IconName.Loop,
                () => TransitionItems(ctx, path, tree, null, []), menu: null, titleVerbatim: false),
        ];
    }

    private List<UiNode> StateRows(BuildContext ctx, string path, StateTree tree, string selected)
    {
        var t = ctx.Tokens;
        var m = ctx.Messages;
        void Add(string? parent) => ChangeStateTree(path, tree => StateTreeEditor.Add(tree, parent, out _state));
        UiNode Tool(string key, IconName icon, string title, Action run, bool enabled = true) => EditorControls.IconButton(t, new IconButtonSpec(
            key, icon, new UiTooltip(m.Get(title)), Color: enabled ? null : t.Color.Text.Disabled, Size: t.Size.ControlSm,
            OnClick: _ => { if (enabled) run(); }));
        var rows = new List<UiNode>
        {
            new()
            {
                Key = "tools",
                Role = UiRole.Toolbar,
                Name = m.Get(I18nKeys.InspectorStateTreeStates),
                Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = 4.0, Padding = new Edges(0.0, 0.0, 4.0, 0.0) },
                Children =
                [
                    Tool("add", IconName.Add, I18nKeys.InspectorStateTreeAdd, () => Add(tree.States.First(s => s.Name == selected).Parent)),
                    Tool("add-inside", IconName.Hierarchy, I18nKeys.InspectorStateTreeAddInside, () => Add(selected)),
                    Tool("earlier", IconName.ChevronUp, I18nKeys.InspectorStateTreeEarlier,
                        () => ChangeStateTree(path, tree => StateTreeEditor.Move(tree, selected, -1)), StateTreeEditor.Beside(tree, selected, -1) is not null),
                    Tool("later", IconName.ChevronDown, I18nKeys.InspectorStateTreeLater,
                        () => ChangeStateTree(path, tree => StateTreeEditor.Move(tree, selected, 1)), StateTreeEditor.Beside(tree, selected, 1) is not null),
                    Tool("delete", IconName.Delete, I18nKeys.InspectorStateTreeDelete,
                        () => ChangeStateTree(path, tree => StateTreeEditor.Remove(tree, selected)), StateTreeEditor.Within(tree, selected).Count < tree.States.Count),
                ],
            },
        };
        foreach (var (state, depth) in StateTreeEditor.Rows(tree))
        {
            UiColor? background = state.Name == selected ? t.Color.Selection.Unfocused : null;
            rows.Add(new UiNode
            {
                Key = $"state-{state.Name}",
                Role = UiRole.TreeItem,
                Name = state.Name,
                Focusable = true,
                States = new UiStates { Selected = state.Name == selected },
                Style = new UiStyle
                {
                    Height = t.Size.FieldRow,
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Padding = new Edges(0.0, 6.0, 0.0, 6.0 + depth * t.Size.Indent),
                    Radius = t.Radius.Sm,
                    Background = background,
                    Color = t.Color.Text.Primary,
                },
                Variants = EditorControls.RowHover(t, background),
                OnClick = _ => { _state = state.Name; Invalidate(); },
                Children = [new UiNode { Key = "name", Style = new UiStyle { MinWidth = 0.0 }, Text = new UiText(state.Name, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true, MaxLines: 1) }],
            });
        }
        return rows;
    }

    private List<UiNode> StateBody(BuildContext ctx, string path, StateTree tree, StateTreeState state, string at)
    {
        var m = ctx.Messages;
        var fields = _options.Fields;
        var within = StateTreeEditor.Within(tree, state.Name);
        var parent = state.Parent ?? string.Empty;
        var rows = new List<UiNode>
        {
            fields.Text(ctx, new TextFieldSpec($"{path}/name", m.Get(I18nKeys.InspectorStateTreeName), state.Name, e =>
            {
                if (e.Phase == FieldPhase.Cancel || e.Apply(state.Name).Trim() is not { Length: > 0 } name || name == state.Name) return;
                ChangeStateTree(path, tree =>
                {
                    var next = StateTreeEditor.Rename(tree, state.Name, name);
                    _state = name;
                    return next;
                });
            })),
            fields.Dropdown(ctx, new DropdownFieldSpec($"{path}/parent", m.Get(I18nKeys.InspectorStateTreeParent), parent,
                [new(string.Empty, m.Get(I18nKeys.InspectorNone)), .. StateTreeEditor.Rows(tree).Where(r => !within.Contains(r.State.Name)).Select(static r => new DropdownOption(r.State.Name, r.State.Name))],
                e =>
                {
                    if (e.Phase == FieldPhase.Cancel || e.Apply(parent) is not { } to || to == parent) return;
                    ChangeStateTree(path, tree => StateTreeEditor.Change(tree, state.Name, s => s with { Parent = to.Length == 0 ? null : to }));
                })),
        };
        rows.AddRange(ConditionItems(ctx, path, ["states", at, "when"], I18nKeys.InspectorStateTreeWhen, state.When,
            change => tree => StateTreeEditor.Change(tree, state.Name, s => s with { When = change(s.When) })));

        // What a state around it or inside it gives, it cannot give as well.
        var around = tree.States.Where(s => within.Contains(s.Name) || StateTreeEditor.Within(tree, s.Name).Contains(state.Name)).SelectMany(static s => s.Components.Keys).ToHashSet(StringComparer.Ordinal);
        rows.Add(StateTreeSection(ctx, "components", I18nKeys.InspectorStateTreeComponents, anchor => PickSubjectAsync(anchor, fields: false,
            given: true, id => around.Contains(id), subject =>
            {
                ChangeStateTree(path, tree => StateTreeEditor.Change(tree, state.Name, s => s with { Components = With(s.Components, subject.Component, new JsonObject()) }));
                _openGroups.Add($"{path}/states/{at}/components/{subject.Component}");
            })));
        foreach (var (component, _) in state.Components)
        {
            rows.Add(StateTreeItem(ctx, $"{path}/states/{at}/components/{component}", InspectorSchema.ComponentTitle(component, m, out var localized), component, !localized,
                [Remove(ctx, path, tree => StateTreeEditor.Change(tree, state.Name, s => s with { Components = With(s.Components, component, null) }))],
                () => _componentSchemas!.TryGetValue(component, out var schema)
                    ? InspectorSchema.FieldsOf(schema).Where(static f => f.Shape is not (JsonFieldShape or EntityFieldShape))
                        .Select(f => BuildFieldNode(ctx, f, new FieldOwner(OwnerKind.StateTree, path, [], component), ["states", at, "components", component, f.Key], readOnly: false)).ToArray()
                    : [Row(Caption(ctx, "unknown", m.Format(I18nKeys.InspectorStateTreeUnknown, ("name", component))))]));
        }

        rows.Add(StateTreeSection(ctx, "set", I18nKeys.InspectorStateTreeSet, anchor => PickSubjectAsync(anchor, fields: true, given: true, static _ => false,
            subject => ChangeStateTree(path, tree => StateTreeEditor.Change(tree, state.Name, s => s with
            {
                Set = With(s.Set, subject.Component, Merged(s.Set.GetValueOrDefault(subject.Component), subject.Field!.Key, StartOf(subject.Field))),
            })))));
        foreach (var (component, values) in state.Set)
        {
            foreach (var (field, _) in values)
            {
                var subject = SubjectOf(component, field);
                rows.Add(StateTreeItem(ctx, $"{path}/states/{at}/set/{component}/{field}", subject is null ? $"{component}.{field}" : SubjectText(m, subject), $"{component}.{field}", verbatim: true,
                    [Remove(ctx, path, tree => StateTreeEditor.Change(tree, state.Name, s =>
                    {
                        var left = Merged(s.Set.GetValueOrDefault(component), field, null);
                        return s with { Set = With(s.Set, component, left.Count == 0 ? null : left) };
                    }))],
                    () => subject?.Field is not { } schema ? [] : [BuildFieldNode(ctx, schema, new FieldOwner(OwnerKind.StateTree, path, [], component), ["states", at, "set", component, field], readOnly: false)]));
            }
        }

        rows.Add(TransitionSection(ctx, path, tree, state.Name));
        rows.AddRange(TransitionItems(ctx, path, tree, state.Name, ["states", at]));
        return rows;

        static Dictionary<string, JsonObject> With(IReadOnlyDictionary<string, JsonObject> values, string component, JsonObject? value)
        {
            var next = new Dictionary<string, JsonObject>(values, StringComparer.Ordinal);
            next.Remove(component);
            if (value is not null) next.Add(component, value);
            return next;
        }

        static JsonObject Merged(JsonObject? values, string field, JsonNode? value)
        {
            var next = values?.DeepClone() as JsonObject ?? [];
            next.Remove(field);
            if (value is not null) next.Add(field, value);
            return next;
        }
    }

    private UiNode TransitionSection(BuildContext ctx, string path, StateTree tree, string? state) =>
        StateTreeSection(ctx, state is null ? "transitions-all" : "transitions", I18nKeys.InspectorStateTreeTransitions, _ =>
        {
            var to = StateTreeEditor.Rows(tree).Select(static r => r.State.Name).FirstOrDefault(n => n != state) ?? tree.States[0].Name;
            ChangeStateTree(path, tree => StateTreeEditor.WithTransitions(tree, state,
                [.. StateTreeEditor.TransitionsOf(tree, state), state is null ? new StateTreeTransition(to, On: "event") : new StateTreeTransition(to, After: 1f)]));
            return Task.CompletedTask;
        });

    private List<UiNode> TransitionItems(BuildContext ctx, string path, StateTree tree, string? state, string[] at)
    {
        var m = ctx.Messages;
        var fields = _options.Fields;
        var rows = new List<UiNode>();
        if (state is null) rows.Add(TransitionSection(ctx, path, tree, null));
        var transitions = StateTreeEditor.TransitionsOf(tree, state);
        for (var i = 0; i < transitions.Count; i++)
        {
            var (index, transition) = (i, transitions[i]);
            string[] here = [.. at, "transitions", index.ToString(CultureInfo.InvariantCulture)];
            var key = $"{path}/{string.Join('/', here)}";
            Func<StateTree, StateTree> Change(Func<StateTreeTransition, StateTreeTransition?> change) => tree =>
                StateTreeEditor.WithTransitions(tree, state, [.. StateTreeEditor.TransitionsOf(tree, state).Select((t, n) => n == index ? change(t) : t).OfType<StateTreeTransition>()]);
            string Why() => string.Join(", ", new[]
            {
                transition.On is { } on ? m.Format(I18nKeys.InspectorStateTreeWhyEvent, ("event", on)) : null,
                transition.After is { } after ? m.Format(I18nKeys.InspectorStateTreeWhyAfter, ("seconds", after.ToString("0.###", CultureInfo.InvariantCulture))) : null,
            }.Concat(transition.When.Select(c => (string?)ConditionText(m, c))).OfType<string>());

            var tools = new List<UiNode>();
            if (index > 0)
            {
                tools.Add(EditorControls.IconButton(ctx.Tokens, new IconButtonSpec("earlier", IconName.ChevronUp, new UiTooltip(m.Get(I18nKeys.InspectorStateTreeEarlier)),
                    Size: ctx.Tokens.Size.ControlSm, OnClick: _ => ChangeStateTree(path, tree =>
                    {
                        var list = StateTreeEditor.TransitionsOf(tree, state).ToList();
                        (list[index - 1], list[index]) = (list[index], list[index - 1]);
                        return StateTreeEditor.WithTransitions(tree, state, list);
                    }))));
            }
            tools.Add(Remove(ctx, path, Change(static _ => null)));
            rows.Add(StateTreeItem(ctx, key, $"→ {transition.To}  {Why()}", $"→ {transition.To}  {Why()}", verbatim: true, tools, () =>
            [
                fields.Dropdown(ctx, new DropdownFieldSpec($"{key}/to", m.Get(I18nKeys.InspectorStateTreeTo), transition.To,
                    StateTreeEditor.Rows(tree).Select(static r => new DropdownOption(r.State.Name, r.State.Name)).ToArray(),
                    e =>
                    {
                        if (e.Phase != FieldPhase.Cancel && e.Apply(transition.To) is var to && to != transition.To) ChangeStateTree(path, Change(t => t with { To = to }));
                    })),
                fields.Text(ctx, new TextFieldSpec($"{key}/on", m.Get(I18nKeys.InspectorStateTreeOn), transition.On ?? string.Empty, e =>
                {
                    if (e.Phase == FieldPhase.Cancel || e.Apply(transition.On ?? string.Empty).Trim() is var on && on == (transition.On ?? string.Empty)) return;
                    ChangeStateTree(path, Change(t => t with { On = on.Length == 0 ? null : on }));
                }, Placeholder: m.Get(I18nKeys.InspectorStateTreeAnyTime))),
                // The time in a state means nothing to a transition out of every state.
                .. state is null ? (IEnumerable<UiNode>)[] : [fields.Number(ctx, new NumberFieldSpec($"{key}/after", m.Get(I18nKeys.InspectorStateTreeAfter), transition.After ?? 0.0, e =>
                {
                    if (e.Phase is FieldPhase.Cancel or FieldPhase.Drag) return;
                    var after = (float)Math.Max(0.0, e.Apply(transition.After ?? 0.0));
                    ChangeStateTree(path, Change(t => t with { After = after > 0f ? after : null }));
                }, new NumberSpec(Unit: "s", Min: 0.0, Step: 0.1)))],
                .. ConditionItems(ctx, path, [.. here, "when"], I18nKeys.InspectorStateTreeIf, transition.When, change => Change(t => t with { When = change(t.When) })),
            ]));
        }
        return rows;
    }

    private List<UiNode> ConditionItems(
        BuildContext ctx, string path, string[] at, string title, IReadOnlyList<StateTreeCondition> conditions,
        Func<Func<IReadOnlyList<StateTreeCondition>, IReadOnlyList<StateTreeCondition>>, Func<StateTree, StateTree>> change)
    {
        var m = ctx.Messages;
        var rows = new List<UiNode>
        {
            StateTreeSection(ctx, "when", title, anchor => PickSubjectAsync(anchor, fields: true, given: false, static _ => false,
                subject => ChangeStateTree(path, change(list => [.. list, StartOf(subject)])))),
        };
        for (var i = 0; i < conditions.Count; i++)
        {
            var (index, condition) = (i, conditions[i]);
            string[] here = [.. at, index.ToString(CultureInfo.InvariantCulture)];
            var key = $"{path}/{string.Join('/', here)}";
            var subject = SubjectOf(condition.Component, condition.Field);
            var op = StateTree.WireName(condition.Op);
            rows.Add(StateTreeItem(ctx, key, ConditionText(m, condition), condition.ToString(), verbatim: true,
                [Remove(ctx, path, change(list => [.. list.Where((_, n) => n != index)]))],
                () =>
                [
                    _options.Fields.Dropdown(ctx, new DropdownFieldSpec($"{key}/op", m.Get(I18nKeys.InspectorStateTreeTest), op,
                        OpsOf(subject?.Field).Select(o => new DropdownOption(StateTree.WireName(o), OpText(m, o))).ToArray(),
                        e =>
                        {
                            if (e.Phase == FieldPhase.Cancel || e.Apply(op) is not { } next || next == op) return;
                            ChangeStateTree(path, change(list => [.. list.Select((c, n) => n == index
                                ? c with { Op = Enum.GetValues<StateTreeOp>().First(o => StateTree.WireName(o) == next) } : c)]));
                        })),
                    .. subject?.Field is not { } field ? (IEnumerable<UiNode>)[] : [BuildFieldNode(ctx,
                        IsPlace(field) ? new SchemaField("metres", m.Get(I18nKeys.InspectorStateTreeDistance), null, new NumberFieldShape(new NumberSpec(Unit: "m", Min: 0.0))) : field with { Default = null },
                        new FieldOwner(OwnerKind.StateTree, path, [], condition.Component), [.. here, "value"], readOnly: false)],
                ]));
        }
        return rows;
    }

    /// <summary>The name of a list, with what adds to it.</summary>
    private static UiNode StateTreeSection(BuildContext ctx, string key, string title, Func<string, Task> add)
    {
        var t = ctx.Tokens;
        return new UiNode
        {
            Key = $"section-{key}",
            Style = new UiStyle { Height = t.Size.FieldRow, Margin = new Edges(4.0, 0.0, 0.0, 0.0), FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center },
            Children =
            [
                new UiNode
                {
                    Key = "title",
                    Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0, Color = t.Color.Text.Tertiary },
                    Text = new UiText(ctx.Messages.Get(title), EditorControls.TextStyleOf(t.Type.Caption), MaxLines: 1),
                },
                EditorControls.IconButton(t, new IconButtonSpec("add", IconName.Add, new UiTooltip(ctx.Messages.Format(I18nKeys.InspectorStateTreeAddTo, ("list", ctx.Messages.Get(title)))),
                    Size: t.Size.ControlSm, OnClick: e => EditorAsync.Track(add(e.NodeId), "inspector.state_tree_add"))),
            ],
        };
    }

    /// <summary>One line that says it all, and opens to be edited.</summary>
    private UiNode StateTreeItem(BuildContext ctx, string key, string text, string full, bool verbatim, IReadOnlyList<UiNode> tools, Func<IReadOnlyList<UiNode>> body)
    {
        var t = ctx.Tokens;
        var open = _openGroups.Contains(key);
        var children = new List<UiNode>
        {
            new()
            {
                Key = "head",
                Style = new UiStyle { Height = t.Size.FieldRow, FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center },
                Children =
                [
                    new UiNode
                    {
                        Key = "toggle",
                        Role = UiRole.Button,
                        Name = text,
                        Tooltip = new UiTooltip(text, Data: [full]),
                        States = new UiStates { Expanded = open },
                        Style = new UiStyle
                        {
                            FlexGrow = 1.0, MinWidth = 0.0, Height = DimensionValue.Percent(100), FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 4.0,
                            Radius = t.Radius.Sm, Color = t.Color.Text.Primary,
                        },
                        Variants = EditorControls.RowHover(t),
                        OnClick = _ =>
                        {
                            if (!_openGroups.Remove(key)) _openGroups.Add(key);
                            Invalidate();
                        },
                        Children =
                        [
                            EditorControls.IconNode("chevron", open ? IconName.ChevronDown : IconName.ChevronRight, t.Size.IconSm, new UiStyle { FlexShrink = 0.0, Color = t.Color.Text.Tertiary }),
                            new UiNode { Key = "text", Style = new UiStyle { MinWidth = 0.0 }, Text = new UiText(text, EditorControls.TextStyleOf(t.Type.Body), Verbatim: verbatim, MaxLines: 1) },
                        ],
                    },
                    .. tools,
                ],
            },
        };
        if (open)
        {
            children.Add(new UiNode
            {
                Key = "items",
                Style = new UiStyle { FlexDirection = FlexDirection.Column, Padding = new Edges(0.0, 0.0, 4.0, t.Size.Indent) },
                Children = _options.Fields.Nested(t.Size.Indent, body),
            });
        }
        return new UiNode { Key = key, Style = new UiStyle { FlexDirection = FlexDirection.Column }, Children = children };
    }

    private UiNode Remove(BuildContext ctx, string path, Func<StateTree, StateTree> change) => EditorControls.IconButton(ctx.Tokens, new IconButtonSpec(
        "remove", IconName.Remove, new UiTooltip(ctx.Messages.Get(I18nKeys.InspectorStateTreeRemove)), Size: ctx.Tokens.Size.ControlSm, OnClick: _ => ChangeStateTree(path, change)));

    private StateTreeSubject? SubjectOf(string component, string? field) =>
        field is null ? new(component, null)
        : _componentSchemas!.TryGetValue(component, out var schema) && InspectorSchema.FieldsOf(schema).FirstOrDefault(f => f.Key == field) is { } found ? new(component, found) : null;

    private static bool IsPlace(SchemaField field) => field.Shape is VectorFieldShape { Size: 3 } or EntityFieldShape;

    /// <summary>What can be asked of a field, the most likely first; none of one that a condition cannot read.</summary>
    private static ImmutableArray<StateTreeOp> OpsOf(SchemaField? field) => field?.Shape switch
    {
        null => [StateTreeOp.Present, StateTreeOp.Absent],
        NumberFieldShape => [StateTreeOp.Less, StateTreeOp.AtMost, StateTreeOp.Greater, StateTreeOp.AtLeast, StateTreeOp.Is, StateTreeOp.IsNot],
        BoolFieldShape or EnumFieldShape or FlagsFieldShape or StringFieldShape => [StateTreeOp.Is, StateTreeOp.IsNot],
        _ => IsPlace(field) ? [StateTreeOp.Closer, StateTreeOp.Farther] : [],
    };

    private static JsonNode StartOf(SchemaField field) => field.Default?.DeepClone() ?? field.Shape switch
    {
        BoolFieldShape => ToWire(field.Shape, JsonValue.Create(false))!,
        EnumFieldShape { Options: [var first, ..] } => JsonValue.Create(first),
        StringFieldShape or AssetFieldShape => JsonValue.Create(string.Empty),
        VectorFieldShape vector => DoubleArrayNode(new double[vector.Size]),
        ColorFieldShape color => DoubleArrayNode(new double[color.Alpha ? 4 : 3]),
        RotationFieldShape => DoubleArrayNode([0.0, 0.0, 0.0, 1.0]),
        _ => JsonValue.Create(0),
    };

    private static StateTreeCondition StartOf(StateTreeSubject subject) => subject.Field is not { } field
        ? new(subject.Component, StateTreeOp.Present)
        : new(subject.Component, OpsOf(field)[0], field.Key, IsPlace(field) ? JsonValue.Create(5) : field.Shape is BoolFieldShape ? ToWire(field.Shape, JsonValue.Create(true)) : StartOf(field));

    private static string OpText(MessageCatalog m, StateTreeOp op) => m.Get(op switch
    {
        StateTreeOp.Present => I18nKeys.InspectorStateTreePresent,
        StateTreeOp.Absent => I18nKeys.InspectorStateTreeAbsent,
        StateTreeOp.Is => I18nKeys.InspectorStateTreeIs,
        StateTreeOp.IsNot => I18nKeys.InspectorStateTreeIsNot,
        StateTreeOp.Less => I18nKeys.InspectorStateTreeLess,
        StateTreeOp.AtMost => I18nKeys.InspectorStateTreeAtMost,
        StateTreeOp.Greater => I18nKeys.InspectorStateTreeGreater,
        StateTreeOp.AtLeast => I18nKeys.InspectorStateTreeAtLeast,
        StateTreeOp.Closer => I18nKeys.InspectorStateTreeCloser,
        _ => I18nKeys.InspectorStateTreeFarther,
    });

    private static string SubjectText(MessageCatalog m, StateTreeSubject subject)
    {
        var component = InspectorSchema.ComponentTitle(subject.Component, m, out _);
        return subject.Field is { } field ? $"{component} · {InspectorSchema.FieldLabel(subject.Component, field, m, out _)}" : component;
    }

    private string ConditionText(MessageCatalog m, StateTreeCondition condition)
    {
        var known = SubjectOf(condition.Component, condition.Field);
        var subject = known is not null ? SubjectText(m, known) : $"{condition.Component}.{condition.Field}";
        var value = condition.Op is StateTreeOp.Closer or StateTreeOp.Farther ? $" {FormatDisplayText(condition.Value)} m"
            : condition.Value is null ? string.Empty
            : known?.Field?.Shape is FlagsFieldShape flags ? $" {EditorFields.FlagNames(m, InspectorSchema.FlagOptions(condition.Component, flags, m), BitsOf(condition.Value))}"
            : known?.Field?.Shape is EnumFieldShape ? $" {InspectorSchema.ValueLabel(condition.Component, FormatDisplayText(condition.Value), m, out _)}"
            : $" {_options.Assets.Named(FormatDisplayText(condition.Value))}";
        return $"{subject} {OpText(m, condition.Op)}{value}";
    }

    /// <summary>Asks for a Component or a field. <paramref name="given"/> leaves out what a state cannot give or write.</summary>
    private async Task PickSubjectAsync(string anchor, bool fields, bool given, Func<string, bool> except, Action<StateTreeSubject> then)
    {
        if (Context() is not { } ctx) return;
        var items = new List<QuickPickItem<JsonObject>>();
        foreach (var (id, schema) in _componentSchemas!)
        {
            var meta = schema["x-icicle"] as JsonObject;
            if (IsTrue(meta?["object"]) || id == StateTreeComponent || (given && (IsTrue(meta?["derived"]) || HiddenComponents.Contains(id))) || except(id)) continue;
            void Item(SchemaField? field) => items.Add(new QuickPickItem<JsonObject>(
                field is null ? id : $"{id}.{field.Key}", new JsonObject { ["component"] = id, ["field"] = field?.Key },
                m => SubjectText(m, new(id, field)), Icons.ComponentIcon(id), Keys: fields ? null : _ => id, Tooltip: _ => field is null ? id : $"{id}.{field.Key}"));
            if (!fields || !given) Item(null);
            if (!fields) continue;
            foreach (var field in InspectorSchema.FieldsOf(schema))
            {
                if (given ? field.Shape is not (JsonFieldShape or EntityFieldShape or GroupFieldShape) : !OpsOf(field).IsEmpty) Item(field);
            }
        }
        var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonObject>(
            Placeholder: fields ? static m => m.Get(I18nKeys.InspectorStateTreeSearch) : static m => m.Get(I18nKeys.InspectorSearchComponents), Items: items, Anchor: anchor));
        if (picked && SubjectOf((string)value!["component"]!, (string?)value["field"]) is { } subject) then(subject);
    }

    /// <summary>Reads where the tree of the one selected Entity is.</summary>
    private async Task<JsonObject?> ReadStateTreeAsync(AppSession app, Dictionary<string, Dictionary<string, JsonNode?>> data) =>
        data.Count == 1 && data.First() is var (entity, components) && components.ContainsKey(StateTreeComponent)
            ? await app.CallAsync("ai.state_tree", new JsonObject { ["entity"] = entity }) as JsonObject
            : null;

    /// <summary>The active states of the selected Entity, and what its last transitions were taken for.</summary>
    private IEnumerable<UiNode> StateTreeNow(BuildContext ctx)
    {
        if (_stateTreeNow is not { } now) yield break;
        var m = ctx.Messages;
        static string Text(JsonNode? node) => JsonNodeHelpers.TryGetString(node, out var text) ? text : string.Empty;
        var active = now["active"] as JsonArray ?? [];
        yield return new UiNode
        {
            Key = "state-tree-active",
            Style = new UiStyle { Color = active.Count == 0 ? ctx.Tokens.Color.Text.Tertiary : ctx.Tokens.Color.Text.Primary, Padding = new Edges(4.0, 0.0, 4.0, 0.0) },
            Text = new UiText(
                active.Count == 0 ? m.Get(I18nKeys.InspectorStateTreeNotStarted) : $"{string.Join(" › ", active.Select(static s => Text(s!["name"])))}   {FormatSeconds(active[^1]!["seconds"])}",
                EditorControls.TextStyleOf(ctx.Tokens.Type.Body), Verbatim: active.Count > 0),
        };
        if (now["recent"] is not JsonArray { Count: > 0 } recent) yield break;
        yield return Row(Caption(ctx, "state-tree-recent", m.Get(I18nKeys.InspectorStateTreeRecent)));
        foreach (var (taken, i) in recent.Reverse().Take(5).Select(static (r, i) => (r!, i)))
            yield return Row(Caption(ctx, $"state-tree-recent-{i}", $"{Text(taken["from"])} → {Text(taken["to"])}  {Text(taken["why"])}".TrimStart(), verbatim: true));

        static string FormatSeconds(JsonNode? node) => JsonNodeHelpers.TryGetDouble(node, out var seconds) ? $"{seconds.ToString("0.0", CultureInfo.InvariantCulture)} s" : string.Empty;
    }
}
