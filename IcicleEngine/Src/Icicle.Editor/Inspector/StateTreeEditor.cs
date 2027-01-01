using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;

namespace Icicle.Editor.Inspector;

/// <summary>Edits of a State Tree. Each gives a tree that the runtime takes, or throws a <see cref="FormatException"/> that says why not.</summary>
public static class StateTreeEditor
{
    public static AssetDocuments<StateTree> Documents(AssetCatalogue assets, Action<EditorToast> toast, Action rebuild) =>
        new(new(assets, StateTree.KindId, AssetSuffixes.StateTree,
            static (_, json) => Task.FromResult(StateTree.Parse(json ?? throw new FormatException("Missing State Tree."))),
            Paths.BaseName, static tree => tree.ToJson(), toast, rebuild));

    /// <summary>The states in the order in which they are shown and tried, each before those inside it, with how deep it is.</summary>
    public static IEnumerable<(StateTreeState State, int Depth)> Rows(StateTree tree)
    {
        IEnumerable<(StateTreeState, int)> Inside(string? parent, int depth) => tree.States.Where(s => s.Parent == parent)
            .SelectMany(s => Inside(s.Name, depth + 1).Prepend((s, depth)));
        return Inside(null, 0);
    }

    /// <summary>A state and all inside it.</summary>
    public static IReadOnlySet<string> Within(StateTree tree, string state)
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { state };
        foreach (var (row, _) in Rows(tree))
        {
            if (row.Parent is { } parent && names.Contains(parent)) names.Add(row.Name);
        }
        return names;
    }

    /// <summary>A new state, the last in <paramref name="parent"/>.</summary>
    public static StateTree Add(StateTree tree, string? parent, out string name)
    {
        var n = 1;
        while (tree.States.Any(s => s.Name == $"state{n}")) n++;
        return Ordered([.. tree.States, new StateTreeState(name = $"state{n}", parent)], tree.Transitions);
    }

    public static StateTree Change(StateTree tree, string state, Func<StateTreeState, StateTreeState> change) =>
        Ordered([.. tree.States.Select(s => s.Name == state ? change(s) : s)], tree.Transitions);

    /// <summary>Gives a state another name, also where it is a parent or where a transition goes to.</summary>
    public static StateTree Rename(StateTree tree, string state, string name)
    {
        IReadOnlyList<StateTreeTransition> To(IReadOnlyList<StateTreeTransition> transitions) =>
            [.. transitions.Select(t => t.To == state ? t with { To = name } : t)];
        return new StateTree(
            [.. tree.States.Select(s => s with
            {
                Name = s.Name == state ? name : s.Name,
                Parent = s.Parent == state ? name : s.Parent,
                Transitions = To(s.Transitions),
            })],
            To(tree.Transitions));
    }

    /// <summary>Without a state, all inside it, and the transitions to them.</summary>
    public static StateTree Remove(StateTree tree, string state)
    {
        var gone = Within(tree, state);
        IReadOnlyList<StateTreeTransition> Left(IReadOnlyList<StateTreeTransition> transitions) => [.. transitions.Where(t => !gone.Contains(t.To))];
        return new StateTree(
            [.. tree.States.Where(s => !gone.Contains(s.Name)).Select(s => s with { Transitions = Left(s.Transitions) })], Left(tree.Transitions));
    }

    /// <summary>The state beside it that is <paramref name="by"/> places on, or null.</summary>
    public static StateTreeState? Beside(StateTree tree, string state, int by)
    {
        var parent = tree.States.First(s => s.Name == state).Parent;
        StateTreeState[] siblings = [.. tree.States.Where(s => s.Parent == parent)];
        return siblings.ElementAtOrDefault(Array.FindIndex(siblings, s => s.Name == state) + by);
    }

    /// <summary>Changes places with the state beside it.</summary>
    public static StateTree Move(StateTree tree, string state, int by)
    {
        if (Beside(tree, state, by) is not { } other) return tree;
        var states = tree.States.ToArray();
        var (a, b) = (Array.FindIndex(states, s => s.Name == state), Array.IndexOf(states, other));
        (states[a], states[b]) = (states[b], states[a]);
        return Ordered(states, tree.Transitions);
    }

    /// <summary>The transitions out of a state, or those of the tree itself when it is null.</summary>
    public static IReadOnlyList<StateTreeTransition> TransitionsOf(StateTree tree, string? state) =>
        state is null ? tree.Transitions : tree.States.First(s => s.Name == state).Transitions;

    /// <summary>A transition out of a state that waits for nothing goes at once.</summary>
    public static StateTree WithTransitions(StateTree tree, string? state, IReadOnlyList<StateTreeTransition> transitions) =>
        state is null ? new StateTree(tree.States, transitions) : Change(tree, state, s => s with
        {
            Transitions = [.. transitions.Select(static t => t is { On: null, After: null, When.Count: 0 } ? t with { After = 0f } : t)],
        });

    // In the file as they are shown.
    private static StateTree Ordered(IReadOnlyList<StateTreeState> states, IReadOnlyList<StateTreeTransition> transitions) =>
        new([.. Rows(new StateTree(states, transitions)).Select(static r => r.State)], transitions);
}
