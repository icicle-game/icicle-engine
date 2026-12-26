using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.UI.Tokens;

namespace Icicle.UI;

/// <summary>Host services required by an active <see cref="UiTextSession"/>.</summary>
public interface IUiTextSessionHost
{
    double Now();
    void Copy(string text);
    void Paste(Action<string> insert);
    void SetIme(HostImeState? state);
}

/// <summary>Caret, selection, and inline IME composition state for the focused text field.</summary>
public readonly record struct UiTextSessionState(
    int Caret,
    bool CaretVisible,
    (int Start, int End) Selection,
    bool ImeComposing,
    string ImePreedit,
    int ImeCursor)
{
    public static readonly UiTextSessionState Empty = new(0, false, (0, 0), false, string.Empty, 0);
}

/// <summary>Outcome of passing a key-down event to <see cref="UiTextSession.Key"/>.</summary>
public enum UiTextKeyResult : byte
{
    Ignored = 0,
    Handled = 1,
    Leave = 2,
}

/// <summary>
/// Single/multi-line text editing session owning caret blink (530 ms / 5000 ms steady), horizontal scroll
/// (<see cref="UiTree.CaretRoom"/> = 2 px), IME composition/preedit, clipboard shortcuts, undo/redo,
/// word movement/deletion, double/triple-click selection, Escape revert, the draft of an inline edit
/// (<see cref="UiTextInput.OnCommit"/>), and Host IME rectangle updates.
/// </summary>
public sealed partial class UiTextSession
{
    private sealed record UiTextDraft(string Seen, string Text);

    [GeneratedRegex(@"[\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex NewlineRunRegex();

    private readonly UiTree _tree;
    private readonly IUiTextSessionHost _host;
    private readonly string _start;
    private int _anchor;
    private int _caret;
    private (string Text, int Cursor)? _preedit;
    private double _caretAt;
    private bool _caretOn = true;
    private HostImeState? _lastSent;
    private bool _hasSentIme;
    private bool _ended;

    // An inline edit: the field as last laid out, since it may be gone or show something else when the edit ends.
    private UiTextInput _input;
    private string? _draft;
    private bool _editing = true;

    public string Id { get; }

    /// <summary>Whether this is an inline edit, which hands over its draft when it ends.</summary>
    public bool Commits => _input.OnCommit is not null;

    public UiTextSession(UiTree tree, LaidOutUiNode entry, IUiTextSessionHost host, bool selectAll)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(host);
        Id = entry.Id;
        _tree = tree;
        _host = host;
        _caretAt = host.Now();
        _input = entry.Node.TextInput ?? throw new ArgumentException($"Node \"{entry.Id}\" has no text input.", nameof(entry));
        _start = TextOf(entry);
        _caret = _start.Length;
        _anchor = (entry.Node.TextInput?.SelectOnFocus ?? selectAll) ? 0 : _caret;
        Reveal(entry);
    }

    /// <summary>Takes over how the field was laid out just now.</summary>
    public void Follow(LaidOutUiNode entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Node.TextInput is { } input) _input = input;
        PlaceIme(ifMoved: true);
    }

    private string TextOf(LaidOutUiNode entry) =>
        entry.Node.TextInput is { OnCommit: not null } input ? _draft ?? input.Value : FieldText(_tree, entry);

    /// <summary>Ends an inline edit without handing over its draft.</summary>
    public void CancelEdit() => EndEdit(commit: false, byKey: true);

    // Whether the edit is over: a bad draft stays in the field when a key asked for it.
    private bool EndEdit(bool commit, bool byKey)
    {
        if (_input.OnCommit is not { } take || !_editing) return true;
        // Taken first, since committing may run a command, and that commits the focused field.
        var draft = _draft;
        _draft = null;
        if (draft is not null && !(commit && string.Equals(draft, _input.Value, StringComparison.Ordinal)))
        {
            var taken = commit && take(draft);
            if (!taken && commit && byKey)
            {
                _draft = draft;
                return false;
            }
            if (!taken)
            {
                _input.OnChange?.Invoke(_input.Value);
                if (commit) _input.OnReverted?.Invoke();
            }
        }
        _editing = false;
        _input.OnEnded?.Invoke(byKey);
        return true;
    }

    /// <summary>Returns the text field's active draft until the owner rebuilds with a changed <see cref="UiTextInput.Value"/>.</summary>
    public static string FieldText(UiTree tree, LaidOutUiNode entry)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(entry);
        var value = entry.Node.TextInput?.Value ?? string.Empty;
        var draft = tree.State.Get<UiTextDraft>(entry.Id, "text");
        if (draft is null || string.Equals(draft.Seen, value, StringComparison.Ordinal))
        {
            return draft?.Text ?? value;
        }
        tree.State.Delete(entry.Id, "text");
        return value;
    }

    public UiTextSessionState State => new(
        Caret: _caret,
        CaretVisible: _caretOn,
        Selection: (Math.Min(_anchor, _caret), Math.Max(_anchor, _caret)),
        ImeComposing: _preedit.HasValue,
        ImePreedit: _preedit?.Text ?? string.Empty,
        ImeCursor: _preedit?.Cursor ?? 0);

    /// <summary>Field text with any active IME preedit spliced at the caret.</summary>
    public string Shown => CurrentEntry is { } entry ? Visible(CurrentEdit(entry)).Text : string.Empty;

    private (string Text, int Caret) Visible(UiTextEdit edit)
    {
        if (_preedit is not { } preedit || preedit.Text.Length == 0) return (edit.Text, edit.Focus);
        var text = string.Concat(edit.Text.AsSpan(0, edit.Focus), preedit.Text.AsSpan(), edit.Text.AsSpan(edit.Focus));
        return (text, edit.Focus + preedit.Cursor);
    }

    /// <summary>Ends the session as leaving the field does, clears horizontal scroll, and clears Host IME state.</summary>
    public void End()
    {
        EndEdit(commit: true, byKey: false);
        _ended = true;
        _tree.State.Delete(Id, "scrollX");
        _host.SetIme(null);
    }

    /// <summary>Discards any in-flight IME composition without changing committed text.</summary>
    public void CancelIme() => _preedit = null;

    /// <summary>Reports the caret rectangle in device pixels to the Host; skips duplicates when <paramref name="ifMoved"/> is true.</summary>
    public void PlaceIme(bool ifMoved = false)
    {
        var entry = CurrentEntry;
        if (entry is null) return;
        var edit = CurrentEdit(entry);
        var s = _tree.Scale;
        var visible = Visible(edit);
        var field = LayoutField(entry, visible.Text);
        var caretRect = field?.Layout.CaretRect(visible.Caret);
        (float X, float Y, float Width, float Height) rect = field is { } f && caretRect is { } r
            ? ((float)((f.X + r.X) * s), (float)((f.Y + r.Y) * s), (float)(Math.Max(1.0, r.Width) * s), (float)(r.Height * s))
            : ((float)(entry.X * s), (float)(entry.Y * s), (float)(entry.Width * s), (float)(entry.Height * s));
        var state = new HostImeState(rect, edit.Text, TextEditHelpers.SelectionOf(edit));
        if (ifMoved && _hasSentIme && Equals(state, _lastSent))
        {
            return;
        }
        _hasSentIme = true;
        _lastSent = state;
        _host.SetIme(state);
    }

    /// <summary>Advances caret blink at <paramref name="now"/> ms; returns true while blinking remains active.</summary>
    public bool Blink(double now, MotionDelayTokens delay)
    {
        ArgumentNullException.ThrowIfNull(delay);
        var since = now - _caretAt;
        if (since >= delay.CaretIdle || delay.CaretBlink <= 0.0)
        {
            _caretOn = true;
            return false;
        }
        _caretOn = since < 0.0 || ((long)Math.Floor(since / delay.CaretBlink) & 1L) == 0L;
        return true;
    }

    /// <summary>Places the caret on single press, selects word on double press, or selects all on triple press.</summary>
    public void Press(double x, double y, bool extend, int clickCount)
    {
        var entry = CurrentEntry;
        if (entry is null) return;
        var edit = CurrentEdit(entry);
        var at = IndexAt(entry, x, y);
        var (anchor, focus) = clickCount >= 3
            ? (0, edit.Text.Length)
            : clickCount == 2
                ? TextEditHelpers.WordAt(edit.Text, at)
                : (extend ? edit.Anchor : at, at);
        Apply(entry, edit with { Anchor = anchor, Focus = focus }, kind: null);
    }

    /// <summary>Inserts typed text over the selection unless IME composition is active.</summary>
    public bool Type(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return !_preedit.HasValue && Insert(text, TextEditKind.Type);
    }

    /// <summary>Processes an IME start, update, cancel, or commit event.</summary>
    public bool Ime(ImeInputEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (CurrentEntry is not { } entry) return false;
        if (e.Phase is ImePhase.Start or ImePhase.Update)
        {
            var cursor = e.Cursor is { } c ? Math.Clamp(c, 0, e.Text.Length) : e.Text.Length;
            _preedit = (e.Text, cursor);
        }
        else
        {
            var wasComposing = _preedit.HasValue;
            _preedit = null;
            if (e.Phase != ImePhase.Cancel)
            {
                if (Insert(e.Text, TextEditKind.Type)) return true;
                if (!wasComposing) return false;
            }
        }
        Reveal(entry);
        PlaceIme(ifMoved: true);
        return true;
    }

    /// <summary>Submits a single-line field as Enter does.</summary>
    public void Submit()
    {
        var entry = CurrentEntry;
        var input = entry?.Node.TextInput;
        if (entry is not null && input is not null && !input.Multiline) Submit(input, CurrentEdit(entry).Text);
    }

    private void Submit(UiTextInput input, string text)
    {
        if (input.OnCommit is null) input.OnSubmit?.Invoke(text);
        else EndEdit(commit: true, byKey: true);
    }

    /// <summary>Processes an editing key-down event; printable bare keys are consumed so <see cref="Type"/> inserts them.</summary>
    public UiTextKeyResult Key(KeyInputEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var entry = CurrentEntry;
        var input = entry?.Node.TextInput;
        if (entry is null || input is null) return UiTextKeyResult.Ignored;

        var ctrl = (e.Modifiers & InputModifier.Control) != 0;
        var shift = (e.Modifiers & InputModifier.Shift) != 0;
        var byWord = ctrl || (e.Modifiers & InputModifier.Alt) != 0;
        var edit = CurrentEdit(entry);
        var (start, end) = TextEditHelpers.SelectionOf(edit);
        var multiline = input.Multiline;

        void Move(int to) =>
            Apply(entry, edit with { Anchor = shift ? edit.Anchor : to, Focus = to }, kind: null);

        switch (e.Key)
        {
            case "ArrowLeft":
                if (start != end && !shift) Move(start);
                else Move(byWord ? TextEditHelpers.PrevWord(edit.Text, edit.Focus) : TextEditHelpers.PrevGrapheme(edit.Text, edit.Focus));
                return UiTextKeyResult.Handled;
            case "ArrowRight":
                if (start != end && !shift) Move(end);
                else Move(byWord ? TextEditHelpers.NextWord(edit.Text, edit.Focus) : TextEditHelpers.NextGrapheme(edit.Text, edit.Focus));
                return UiTextKeyResult.Handled;
            case "ArrowUp":
            case "ArrowDown":
                if (!multiline) return UiTextKeyResult.Ignored;
                Move(LineMove(entry, edit, down: e.Key == "ArrowDown"));
                return UiTextKeyResult.Handled;
            case "Home":
            case "End":
                if (ctrl && !multiline) return UiTextKeyResult.Ignored;
                var toEnd = e.Key == "End";
                Move(multiline && !ctrl ? LineEdge(entry, edit, toEnd) : toEnd ? edit.Text.Length : 0);
                return UiTextKeyResult.Handled;
            case "Backspace":
                Apply(entry, TextEditHelpers.DeleteBackward(edit, ctrl), TextEditKind.Delete);
                return UiTextKeyResult.Handled;
            case "Delete":
                Apply(entry, TextEditHelpers.DeleteForward(edit, ctrl), TextEditKind.Delete);
                return UiTextKeyResult.Handled;
            case "Enter":
                if (multiline && !ctrl) Apply(entry, TextEditHelpers.ReplaceSelection(edit, "\n"), TextEditKind.Other);
                else Submit(input, edit.Text);
                return UiTextKeyResult.Handled;
            case "Escape":
                if (input.OnCommit is not null)
                {
                    CancelEdit();
                    return input.OnEnded is null ? UiTextKeyResult.Leave : UiTextKeyResult.Handled;
                }
                if (input.OnEscape is not null)
                {
                    input.OnEscape();
                    return UiTextKeyResult.Handled;
                }
                if (!string.Equals(edit.Text, _start, StringComparison.Ordinal))
                {
                    Apply(entry, new UiTextEdit(_start, 0, 0), TextEditKind.Other);
                }
                return UiTextKeyResult.Leave;
        }

        if (ctrl && (e.Modifiers & (InputModifier.Alt | InputModifier.Meta)) == 0 && e.Key.Length == 1)
        {
            switch (char.ToLowerInvariant(e.Key[0]))
            {
                case 'a':
                    Apply(entry, edit with { Anchor = 0, Focus = edit.Text.Length }, kind: null);
                    return UiTextKeyResult.Handled;
                case 'c':
                case 'x':
                    var picked = edit.Text[start..end];
                    if (picked.Length > 0)
                    {
                        _host.Copy(picked);
                        if (char.ToLowerInvariant(e.Key[0]) == 'x')
                        {
                            Apply(entry, TextEditHelpers.ReplaceSelection(edit, string.Empty), TextEditKind.Delete);
                        }
                    }
                    return UiTextKeyResult.Handled;
                case 'v':
                    _host.Paste(text => Insert(
                        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'),
                        TextEditKind.Other));
                    return UiTextKeyResult.Handled;
                case 'z':
                case 'y':
                    var stack = UndoStack();
                    var step = char.ToLowerInvariant(e.Key[0]) == 'y' || shift
                        ? stack.Redo(edit)
                        : stack.Undo(edit);
                    if (step is { } restored)
                    {
                        Apply(entry, restored, kind: null);
                    }
                    return UiTextKeyResult.Handled;
            }
        }

        // Bare printable keys arrive as text events; swallow here so shortcuts do not intercept typing.
        return e.Key.Length == 1 && (e.Modifiers & (InputModifier.Control | InputModifier.Alt | InputModifier.Meta)) == 0
            ? UiTextKeyResult.Handled
            : UiTextKeyResult.Ignored;
    }

    private LaidOutUiNode? CurrentEntry
    {
        get
        {
            if (_ended) return null;
            var entry = _tree.FindLayout(Id);
            return entry?.Node.TextInput is not null ? entry : null;
        }
    }

    private UiTextEdit CurrentEdit(LaidOutUiNode entry)
    {
        var text = TextOf(entry);
        return new UiTextEdit(
            text,
            Math.Clamp(_anchor, 0, text.Length),
            Math.Clamp(_caret, 0, text.Length));
    }

    private TextUndoStack UndoStack()
    {
        var stack = _tree.State.Get<TextUndoStack>(Id, "undo");
        if (stack is null)
        {
            stack = new TextUndoStack();
            _tree.State.Set(Id, "undo", stack);
        }
        return stack;
    }

    private void Apply(LaidOutUiNode entry, UiTextEdit next, TextEditKind? kind)
    {
        var before = CurrentEdit(entry);
        _caretAt = _host.Now();
        _caretOn = true;
        var changed = !string.Equals(next.Text, before.Text, StringComparison.Ordinal);
        if (kind is { } k && changed)
        {
            UndoStack().Record(before, k, _caretAt);
        }
        _anchor = next.Anchor;
        _caret = next.Focus;
        if (changed)
        {
            if (entry.Node.TextInput is { OnCommit: not null }) (_draft, _editing) = (next.Text, true);
            else _tree.State.Set(entry.Id, "text", new UiTextDraft(entry.Node.TextInput?.Value ?? string.Empty, next.Text));
            entry.Node.TextInput?.OnChange?.Invoke(next.Text);
            if (_ended) return;
        }
        Reveal(entry);
        PlaceIme();
    }

    private bool Insert(string inserted, TextEditKind kind)
    {
        var entry = CurrentEntry;
        if (entry is null || inserted.Length == 0) return false;
        var text = entry.Node.TextInput!.Multiline
            ? inserted
            : NewlineRunRegex().Replace(inserted, " ");
        Apply(entry, TextEditHelpers.ReplaceSelection(CurrentEdit(entry), text), kind);
        return true;
    }

    private UiTextFieldLayout? LayoutField(LaidOutUiNode entry, string text)
    {
        var engine = _tree.TextEngine;
        if (engine is null) return null;
        return UiTree.TextFieldLayout(engine, entry, text, _tree.Locale, UiTree.TextScroll(_tree, entry.Id));
    }

    private int IndexAt(LaidOutUiNode entry, double x, double y)
    {
        var text = TextOf(entry);
        return LayoutField(entry, text) is { } f
            ? f.Layout.HitTest(x - f.X, y - f.Y)
            : text.Length;
    }

    private void Reveal(LaidOutUiNode entry)
    {
        if (entry.Node.TextInput?.Multiline == true) return;
        var visible = Visible(CurrentEdit(entry));
        if (LayoutField(entry, visible.Text) is not { } field) return;
        var x = field.Layout.CaretRect(visible.Caret).X;
        var room = Math.Max(0.0, entry.ContentWidth - UiTree.CaretRoom);
        var scroll = UiTree.TextScroll(_tree, entry.Id);
        if (x - scroll > room) scroll = x - room;
        if (x < scroll) scroll = x;
        scroll = Math.Min(scroll, Math.Max(0.0, field.Layout.Width - room));
        if (scroll > 0.0) _tree.State.Set(entry.Id, "scrollX", scroll);
        else _tree.State.Delete(entry.Id, "scrollX");
    }

    private int LineMove(LaidOutUiNode entry, UiTextEdit edit, bool down)
    {
        if (LayoutField(entry, edit.Text) is not { } field)
        {
            return down ? edit.Text.Length : 0;
        }
        var r = field.Layout.CaretRect(edit.Focus);
        var line = field.Layout.LineOf(edit.Focus);
        if (down ? line >= field.Layout.LineCount - 1 : line <= 0)
        {
            return down ? edit.Text.Length : 0;
        }
        return field.Layout.HitTest(r.X, down ? r.Y + r.Height + 1.0 : r.Y - 1.0);
    }

    private int LineEdge(LaidOutUiNode entry, UiTextEdit edit, bool toEnd)
    {
        if (LayoutField(entry, edit.Text) is not { } field)
        {
            return toEnd ? edit.Text.Length : 0;
        }
        var idx = field.Layout.LineOf(edit.Focus);
        if (idx < 0) return toEnd ? edit.Text.Length : 0;
        var line = field.Layout.Lines[idx];
        return toEnd ? line.End : line.Start;
    }
}
