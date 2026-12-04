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
/// Virtualized list, tree, or grid controller uniting <see cref="ListSelection{T}"/>,
/// keyboard navigation, context menus, scroll reveal, and inline rename.
/// </summary>
public sealed class EditorList<T> where T : notnull
{
    private sealed record BuildSnapshot(int Number, IReadOnlyList<T> Ids);
    private sealed record PendingTarget(bool HasId, T? Id, bool Focus, int After);
    private sealed class RenameState(T id, string draft)
    {
        public T Id { get; } = id;
        public string Draft { get; set; } = draft;
    }

    private readonly EditorListOptions<T> _options;
    private readonly IEqualityComparer<T> _comparer;
    private readonly ListSelection<T> _selection;
    private readonly ConditionalWeakTable<UiNode, BuildSnapshot> _builds = new();
    private int _built;
    private PendingTarget? _wanted;
    private RenameState? _renaming;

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
        var wrapped = list with
        {
            Focusable = true,
            DefaultFocus = true,
            OnKeyDown = e => HandleKeyDown(e, keys),
            OnPointerDown = e =>
            {
                if (string.Equals(e.TargetId, e.NodeId, StringComparison.Ordinal) && e.Button == 0)
                    _selection.Press(default, e.Modifiers);
            },
            OnRightClick = _options.Menu is not null
                ? e =>
                {
                    if (list.Virtual is null || string.Equals(e.TargetId, e.NodeId, StringComparison.Ordinal))
                        OpenMenu(default, e);
                }
                : list.OnRightClick,
        };
        _builds.Add(wrapped, new BuildSnapshot(++_built, _options.Rows()));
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

    public bool TryGetFocused(out T id)
    {
        var info = FocusedRow();
        if (info is { } f)
        {
            id = f.Id;
            return true;
        }
        id = default!;
        return false;
    }

    public void StartRename(T id)
    {
        if (_options.Rename is null) return;
        EndRename(keep: true, refocus: false);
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
                Value = now.Draft,
                Style = EditorControls.TextStyleOf(caption ? t.Type.Caption : t.Type.Body),
                SelectOnFocus = true,
                SelectionColor = t.Color.Selection.Focused,
                OnChange = text =>
                {
                    now.Draft = text;
                    _options.Rebuild();
                },
                OnSubmit = _ => EndRename(keep: true, refocus: true),
                OnEscape = () => EndRename(keep: false, refocus: true),
            },
            Style = EditorControls.MergeStyle(baseStyle, style),
            OnBlur = () =>
            {
                if (ReferenceEquals(_renaming, now))
                    EndRename(keep: true, refocus: false);
            },
        };
    }

    public void Frame()
    {
        if (_renaming is not null)
        {
            var active = _options.Get().Active;
            if (active is null || !_comparer.Equals(active, _renaming.Id))
                EndRename(keep: false, refocus: false);
        }
        if (_wanted is not null && Settle(_wanted))
            _wanted = null;
    }

    private (UiSurface Surface, LaidOutUiNode Box, UiVirtual? Virtual, BuildSnapshot Build)? Laid()
    {
        var s = _options.Surface();
        var box = s?.Tree.FindKey(_options.Key);
        if (s is null || box is null || !_builds.TryGetValue(box.Node, out var build))
            return null;
        return (s, box, box.Node.Virtual, build);
    }

    private (UiSurface Surface, LaidOutUiNode Box, UiVirtual Virtual, int Index, T Id)? FocusedRow()
    {
        var now = Laid();
        if (now is not { Virtual: { } virt } n) return null;
        var focused = n.Surface.State.FocusedId;
        var at = focused is null ? null : n.Surface.Tree.VirtualIndexOf(focused);
        if (!at.HasValue || at.Value < 0 || at.Value >= n.Build.Ids.Count) return null;
        return (n.Surface, n.Box, virt, at.Value, n.Build.Ids[at.Value]);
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
        if (at < 0 || laid.Virtual is null) return laid.Build.Number > target.After;
        if (target.Focus)
        {
            laid.Surface.FocusIndex(laid.Box.Id, at);
            return true;
        }
        var (columns, pitch) = Spacing(laid.Virtual, laid.Box.ContentWidth);
        var top = (at / columns) * pitch;
        var (x, y) = laid.Surface.Tree.ScrollPosition(laid.Box.Id);
        if (top < y || top + laid.Virtual.RowHeight > y + laid.Box.Height)
        {
            var middle = top + (laid.Virtual.RowHeight - laid.Box.Height) / 2.0;
            var clamped = Math.Max(0.0, Math.Min(laid.Box.ScrollHeight - laid.Box.Height, middle));
            laid.Surface.Tree.ScrollTo(laid.Box.Id, x, clamped);
            _options.RequestFrame();
        }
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

    private void EndRename(bool keep, bool refocus)
    {
        var was = _renaming;
        if (was is null || _options.Rename is null) return;
        _renaming = null;
        if (refocus) Want(hasId: true, was.Id, focus: true);
        if (keep && was.Draft.Length > 0 && !string.Equals(was.Draft, _options.Rename.Name(was.Id), StringComparison.Ordinal))
            _options.Rename.Commit(was.Id, was.Draft);
        _options.Rebuild();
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
        var (columns, pitch) = Spacing(n.Virtual, n.Box.ContentWidth);
        var page = Math.Max(1, (int)Math.Floor(n.Box.Height / pitch) - 1) * columns;
        var pressed = e.Key;
        var by = page;
        if (n.Virtual.CellWidth.HasValue)
        {
            if (pressed is "ArrowUp" or "ArrowDown")
            {
                pressed = pressed == "ArrowUp" ? "PageUp" : "PageDown";
                by = columns;
            }
            else if (pressed is "ArrowLeft" or "ArrowRight")
            {
                pressed = pressed == "ArrowLeft" ? "ArrowUp" : "ArrowDown";
            }
        }
        var to = _selection.Key(pressed, e.Modifiers, n.Index, by);
        if (!to.HasValue) return;
        n.Surface.FocusIndex(n.Box.Id, to.Value);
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

    private static (int Columns, double Pitch) Spacing(UiVirtual virt, double width)
    {
        if (!virt.CellWidth.HasValue) return (1, virt.RowHeight);
        var gap = virt.Gap ?? 0.0;
        var cols = Math.Max(1, (int)Math.Floor((width + gap) / (virt.CellWidth.Value + gap)));
        return (cols, virt.RowHeight + gap);
    }
}
