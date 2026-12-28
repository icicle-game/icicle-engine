using System.Runtime.CompilerServices;
using Icicle.Core;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Controls;

public sealed record InlineRenameSpec<T>(
    Func<MessageCatalog, string> Label,
    Func<T, string> Name,
    Action<T, string> Commit) where T : notnull;

public sealed record EditorListOptions<T>(
    string Panel,
    string Key,
    Func<IReadOnlyList<T>> Rows,
    Func<Selection<T>> Get,
    Action<Selection<T>> Set,
    Func<UiSurface?> Surface,
    Action Rebuild,
    Action RequestFrame,
    IEqualityComparer<T>? Comparer = null,
    Action<T>? Activate = null,
    IMenuController? Menus = null,
    Func<T?, IReadOnlyList<MenuEntry>>? Menu = null,
    InlineRenameSpec<T>? Rename = null) where T : notnull;

/// <summary>
/// Virtualized list, tree, or grid controller uniting <see cref="ListSelection{T}"/>, which follows the focus the
/// <see cref="UiSurface"/> moves, with context menus, scroll reveal, and inline rename.
/// </summary>
public sealed class EditorList<T> where T : notnull
{
    private sealed record BuildSnapshot(int Number, IReadOnlyList<T> Ids);
    private sealed record PendingTarget(bool HasId, T? Id, bool Focus, int After);
    private sealed record RenameState(T Id, string Name);

    private readonly EditorListOptions<T> _options;
    private readonly IEqualityComparer<T> _comparer;
    private readonly ListSelection<T> _selection;
    private readonly ConditionalWeakTable<UiNode, BuildSnapshot> _builds = new();
    private int _built;
    private PendingTarget? _wanted;
    private RenameState? _renaming;
    private string? _focusedNode;

    public EditorList(EditorListOptions<T> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _comparer = options.Comparer ?? EqualityComparer<T>.Default;
        _selection = new ListSelection<T>(options.Rows, options.Get, options.Set, _comparer);
    }

    /// <summary>Wraps a virtual list/grid node (or empty placeholder) with list keyboard, press, and menu handlers.</summary>
    public UiNode Node(UiNode list, Func<UiKeyEvent, T, int, bool>? keys = null)
    {
        ArgumentNullException.ThrowIfNull(list);
        var rows = _options.Rows();
        var wrapped = list with
        {
            Virtual = list.Virtual is { } items ? items with { OnMove = (i, modifiers) => _selection.Focused(rows[i], modifiers) } : null,
            Focusable = true,
            DefaultFocus = true,
            OnKeyDown = e => HandleKeyDown(e, keys),
            OnPointerDown = e =>
            {
                if (string.Equals(e.TargetId, e.NodeId, StringComparison.Ordinal) && e.Button == 0)
                    _selection.PressEmpty(e.Modifiers);
            },
            OnRightClick = _options.Menu is not null
                ? e =>
                {
                    if (list.Virtual is null || string.Equals(e.TargetId, e.NodeId, StringComparison.Ordinal))
                        OpenMenu(default, e);
                }
                : list.OnRightClick,
        };
        _builds.Add(wrapped, new BuildSnapshot(++_built, rows));
        return wrapped;
    }

    /// <summary>Decorates a row node with selection state, click/double-click, and context menu handling.</summary>
    public UiNode Row(T id, UiNode row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var selected = _options.Get().Contains(id, _comparer);
        return row with
        {
            States = (row.States ?? new UiStates()) with { Selected = selected },
            OnPointerDown = e =>
            {
                if (e.Button == 0) _selection.Press(id, e.Modifiers);
            },
            OnClick = e =>
            {
                _selection.Release(id, dragged: false);
                if (e.ClickCount == 2) _options.Activate?.Invoke(id);
            },
            OnRightClick = _options.Menu is not null
                ? e =>
                {
                    if (!_options.Get().Contains(id, _comparer))
                    {
                        _selection.Press(id, InputModifier.None);
                        _selection.Release(id, dragged: false);
                    }
                    OpenMenu(id, e);
                }
                : row.OnRightClick,
        };
    }

    /// <summary>Returns focused or unfocused selection background color for <paramref name="id"/>, or null when unselected.</summary>
    public UiColor? Background(DesignTokens tokens, T id)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (!_options.Get().Contains(id, _comparer)) return null;
        return string.Equals(_options.Surface()?.FocusedPanel(), _options.Panel, StringComparison.Ordinal)
            ? tokens.Color.Selection.Focused
            : tokens.Color.Selection.Unfocused;
    }

    public void Go(T id)
    {
        _selection.Press(id, InputModifier.None);
        _selection.Release(id, dragged: false);
        Want(hasId: true, id, focus: true);
    }

    public void Reveal(T id) => Want(hasId: true, id, focus: false);

    public void Focus(T id) => Want(hasId: true, id, focus: true);

    public void FocusList() => Want(hasId: false, default, focus: true);

    public void StartRename(T id)
    {
        if (_options.Rename is null) return;
        _renaming = new RenameState(id, _options.Rename.Name(id));
        Want(hasId: true, id, focus: false);
        _options.Rebuild();
    }

    public UiNode? RenameBox(BuildContext ctx, T id, bool caption = false, UiStyle? style = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var now = _renaming;
        if (_options.Rename is null || now is null || !_comparer.Equals(now.Id, id))
            return null;
        var t = ctx.Tokens;
        var baseStyle = new UiStyle
        {
            MinWidth = 0,
            Padding = Edges.Symmetric(0, 4),
            Radius = t.Radius.Sm,
            Background = t.Color.Surface.Input,
            Border = new UiBorder(t.Stroke.Hairline, t.Color.Focus.Ring),
            Color = t.Color.Text.Primary,
        };
        return new UiNode
        {
            Key = $"{_options.Key}-rename",
            Role = UiRole.Textbox,
            Name = _options.Rename.Label(ctx.Messages),
            AutoFocus = true,
            TextInput = new UiTextInput
            {
                Value = now.Name,
                Style = EditorControls.TextStyleOf(caption ? t.Type.Caption : t.Type.Body),
                SelectOnFocus = true,
                SelectionColor = t.Color.Selection.Focused,
                OnCommit = text =>
                {
                    if (text.Length > 0) _options.Rename.Commit(now.Id, text);
                    return true;
                },
                OnEnded = byKey =>
                {
                    if (byKey) Want(hasId: true, now.Id, focus: true);
                    if (ReferenceEquals(_renaming, now)) _renaming = null;
                    _options.Rebuild();
                },
            },
            Style = EditorControls.MergeStyle(baseStyle, style),
        };
    }

    public void Frame()
    {
        if (_renaming is not null && (_options.Get().Active is not { } active || !_comparer.Equals(active, _renaming.Id)))
        {
            _renaming = null;
            _options.Rebuild();
        }
        if (_wanted is not null && Settle(_wanted))
            _wanted = null;
        KeepFocus();
    }

    // An item that is renamed, moved or deleted takes the focus away with it: the selected item gets it, else the list.
    private void KeepFocus()
    {
        if (_options.Surface() is not { } surface) return;
        var before = _focusedNode;
        _focusedNode = FocusedRow() is null ? null : surface.State.FocusedId;
        if (before is null || surface.State.FocusedId is not null || _wanted is not null || surface.Tree.FindLayout(before) is not null) return;
        if (_options.Get().Active is { } active && _options.Rows().Contains(active, _comparer)) Focus(active);
        else FocusList();
    }

    private (UiSurface Surface, LaidOutUiNode Box, BuildSnapshot Build)? Laid()
    {
        var s = _options.Surface();
        var box = s?.Tree.FindKey(_options.Key);
        if (s is null || box is null || !_builds.TryGetValue(box.Node, out var build))
            return null;
        return (s, box, build);
    }

    private (int Index, T Id)? FocusedRow()
    {
        if (Laid() is not { Box.Node.Virtual: not null } n) return null;
        var tree = n.Surface.Tree;
        var focused = n.Surface.State.FocusedId is { } id ? tree.FindLayout(id) : null;
        var at = focused?.Parent?.Id == n.Box.Id ? tree.VirtualIndexOf(focused.Id) : null;
        if (!at.HasValue || at.Value < 0 || at.Value >= n.Build.Ids.Count) return null;
        return (at.Value, n.Build.Ids[at.Value]);
    }

    private bool Settle(PendingTarget target)
    {
        var now = Laid();
        if (!target.HasId)
        {
            if (now is { } n) n.Surface.Focus(n.Box.Id);
            return true;
        }
        if (now is not { } laid) return false;
        var at = IndexOf(laid.Build.Ids, target.Id!);
        if (at < 0 || laid.Box.Node.Virtual is null) return laid.Build.Number > target.After;
        if (target.Focus)
        {
            laid.Surface.FocusIndex(laid.Box.Id, at, laid.Surface.State.Modality);
            return true;
        }
        laid.Surface.Tree.ScrollToIndex(laid.Box.Id, at, UiScrollAlign.Center);
        _options.RequestFrame();
        return true;
    }

    private void Want(bool hasId, T? id, bool focus)
    {
        var next = new PendingTarget(hasId, id, focus, _built);
        _wanted = Settle(next) ? null : next;
        if (_wanted is null) return;
        _options.Rebuild();
        _options.RequestFrame();
    }

    private void OpenMenu(T? id, UiPointerEvent e)
    {
        if (_options.Menu is null || _options.Menus is null) return;
        _options.Menus.Context(_options.Menu(id), e.X, e.Y, e.Keyboard);
    }

    private void HandleKeyDown(UiKeyEvent e, Func<UiKeyEvent, T, int, bool>? keys)
    {
        var now = FocusedRow();
        if (now is not { } n || (e.Modifiers & InputModifier.Alt) != 0) return;
        if (keys is not null && keys(e, n.Id, n.Index))
        {
            e.Stop();
            return;
        }
        if (e.Key != " " || (e.Modifiers & InputModifier.Shift) != 0) return;
        _selection.Space(n.Id, e.Modifiers);
        e.Stop();
    }

    private int IndexOf(IReadOnlyList<T> list, T target)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (_comparer.Equals(list[i], target)) return i;
        }
        return -1;
    }
}
