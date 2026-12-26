using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Text;

namespace Icicle.UI.Tests;

public sealed class UiTextSessionTests
{
    private static readonly Lazy<TextEngine> SharedEngine =
        new(() => TextEngine.LoadAsync().GetAwaiter().GetResult());

    private static TextEngine Engine => SharedEngine.Value;

    private static (UiTree Tree, UiSurface Surface, FakeHostInput Host, List<string> Changes, List<string> Submits, Func<double> GetClock, Action<double> SetClock)
        CreateField(string initial, bool multiline = false, double width = 200, double height = 30, bool? selectOnFocus = null, Action? onEscape = null, Action<string>? onChange = null)
    {
        var clock = 0.0;
        var changes = new List<string>();
        var submits = new List<string>();
        var host = new FakeHostInput();
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 400, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "field",
                    Style = new UiStyle { Width = width, Height = height },
                    TextInput = new UiTextInput
                    {
                        Value = initial,
                        Style = new TextStyle("ui", 12, 16),
                        Multiline = multiline,
                        SelectOnFocus = selectOnFocus,
                        OnChange = onChange ?? changes.Add,
                        OnSubmit = submits.Add,
                        OnEscape = onEscape,
                    },
                },
            ],
        }, 400, 200, scale: 2.0);
        tree.Layout(Engine);
        var surface = new UiSurface(tree, new UiSurfaceOptions(Now: () => clock));
        return (tree, surface, host, changes, submits, () => clock, t => clock = t);
    }

    private static KeyInputEvent KeyDown(string key, string code = "", InputModifier mods = InputModifier.None) =>
        new("main", KeyPhase.Down, code, key, Repeat: false, Modifiers: mods);

    [Fact]
    public void PastingWhatTheHostClipboardReturnsAtOnceLetsAFailingInsertReachDispatch()
    {
        var (_, surface, host, _, _, _, _) = CreateField("", onChange: _ => throw new InvalidOperationException("change failed"));
        host.ClipboardValue = "pasted";
        surface.Update(host);
        surface.Focus("root/field", UiInputModality.Keyboard);

        var error = Assert.Throws<InvalidOperationException>(() => surface.Dispatch(KeyDown("v", "KeyV", InputModifier.Control), host));
        Assert.Equal("change failed", error.Message);
    }

    [Fact]
    public void KeyboardFocusSelectsAllTypingReplacesAndUndoRedoMergesWithin1000Ms()
    {
        var (tree, surface, host, changes, _, _, setClock) = CreateField("hello");
        surface.Update(host);
        surface.Focus("root/field", UiInputModality.Keyboard);
        Assert.Equal((0, 5), surface.State.Selection);
        Assert.True(surface.State.FocusVisible);

        // First burst replaces selection ("hello" -> "ab").
        setClock(100);
        Assert.True(surface.Dispatch(new TextInputEvent("main", "a"), host));
        setClock(300);
        Assert.True(surface.Dispatch(new TextInputEvent("main", "b"), host));
        Assert.Equal("ab", surface.DisplayTextFor(tree.FindLayout("root/field")!));

        // Second burst after 1000 ms creates a distinct undo entry.
        setClock(1500);
        surface.Dispatch(new TextInputEvent("main", "!"), host);
        Assert.Equal("ab!", surface.DisplayTextFor(tree.FindLayout("root/field")!));

        // Ctrl+Z undoes "!" first, then "ab" back to "hello".
        surface.Dispatch(KeyDown("z", "KeyZ", InputModifier.Control), host);
        Assert.Equal("ab", surface.DisplayTextFor(tree.FindLayout("root/field")!));
        surface.Dispatch(KeyDown("z", "KeyZ", InputModifier.Control), host);
        Assert.Equal("hello", surface.DisplayTextFor(tree.FindLayout("root/field")!));

        // Ctrl+Shift+Z and Ctrl+Y both redo.
        surface.Dispatch(KeyDown("z", "KeyZ", InputModifier.Control | InputModifier.Shift), host);
        Assert.Equal("ab", surface.DisplayTextFor(tree.FindLayout("root/field")!));
        surface.Dispatch(KeyDown("y", "KeyY", InputModifier.Control), host);
        Assert.Equal("ab!", surface.DisplayTextFor(tree.FindLayout("root/field")!));
        Assert.NotEmpty(changes);
    }

    [Fact]
    public void ImeCompositionBlocksPlainTypeDisplaysPreeditCancelsAndCommits()
    {
        var (tree, surface, host, _, _, _, _) = CreateField("hi");
        var entry = tree.FindLayout("root/field")!;
        surface.Update(host);
        surface.Focus("root/field", UiInputModality.Pointer);
        Assert.Equal(2, surface.State.Caret);

        // Start & update preedit.
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Start, "n", 1), host));
        Assert.True(surface.State.ImeComposing);
        Assert.Equal("n", surface.State.ImePreedit);
        Assert.Equal("hin", surface.DisplayTextFor(entry));

        // Plain TextInputEvent is blocked during composition; Escape does not leave field.
        Assert.False(surface.Dispatch(new TextInputEvent("main", "x"), host));
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Update, "ni", 2), host));
        Assert.Equal("hini", surface.DisplayTextFor(entry));

        // Cancel drops preedit without altering value.
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Cancel, ""), host));
        Assert.False(surface.State.ImeComposing);
        Assert.Equal("hi", surface.DisplayTextFor(entry));

        // Commit inserts finalized text.
        surface.Dispatch(new ImeInputEvent("main", ImePhase.Start, "zh", 2), host);
        surface.Dispatch(new ImeInputEvent("main", ImePhase.Commit, "中"), host);
        Assert.False(surface.State.ImeComposing);
        Assert.Equal("hi中", surface.DisplayTextFor(entry));

        // Host IME rectangle is reported in device pixels (scale = 2.0).
        var lastIme = host.ImeHistory.Last().State;
        Assert.NotNull(lastIme);
        Assert.Equal("hi中", lastIme!.Text);
        Assert.True(lastIme.Rect.Width >= 2f);
        Assert.True(lastIme.Rect.Height > 0f);
    }

    [Fact]
    public void ImeCandidateFollowsTheVisibleCaretAndScrollWithoutCommittingPreedit()
    {
        var (tree, surface, host, changes, _, _, _) = CreateField("hi", width: 40);
        surface.Update(host);
        surface.Focus("root/field", UiInputModality.Pointer);
        var initial = host.ImeHistory.Last().State!;

        surface.Dispatch(new ImeInputEvent("main", ImePhase.Start, "ni", 1), host);
        var first = host.ImeHistory.Last().State!;
        Assert.True(first.Rect.X > initial.Rect.X);
        surface.Dispatch(new ImeInputEvent("main", ImePhase.Update, "ni", 2), host);
        Assert.True(host.ImeHistory.Last().State!.Rect.X > first.Rect.X);

        surface.Dispatch(new ImeInputEvent("main", ImePhase.Update, "nihaoshijie", 11), host);
        var scrolled = host.ImeHistory.Last().State!;
        Assert.True(UiTree.TextScroll(tree, "root/field") > 0);
        Assert.True(scrolled.Rect.X + scrolled.Rect.Width <= 40 * tree.Scale);
        Assert.Equal(initial.Text, scrolled.Text);
        Assert.Equal(initial.Selection, scrolled.Selection);
        Assert.Empty(changes);

        surface.Dispatch(new ImeInputEvent("main", ImePhase.Cancel, ""), host);
        Assert.Equal(0, UiTree.TextScroll(tree, "root/field"));
        Assert.Equal(initial, host.ImeHistory.Last().State);
    }

    [Fact]
    public void ImeClampsOutOfRangeAndSurrogateCursorsAndHandlesEmptyCommit()
    {
        var (tree, surface, host, _, _, _, _) = CreateField("hi");
        var entry = tree.FindLayout("root/field")!;
        surface.Update(host);
        surface.Focus("root/field", UiInputModality.Pointer);

        // Negative cursor clamps to 0.
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Start, "n", -5), host));
        Assert.Equal(0, surface.State.ImeCursor);

        // Cursor beyond preedit UTF-16 length clamps to Text.Length.
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Update, "ni", 99), host));
        Assert.Equal(2, surface.State.ImeCursor);

        // Surrogate-pair emoji has UTF-16 length 2 ("a😀".Length == 3).
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Update, "a\U0001F600", 10), host));
        Assert.Equal(3, surface.State.ImeCursor);
        Assert.Equal("hia\U0001F600", surface.DisplayTextFor(entry));

        // Empty commit while composing clears preedit cleanly without altering text.
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Commit, ""), host));
        Assert.False(surface.State.ImeComposing);
        Assert.Equal("", surface.State.ImePreedit);
        Assert.Equal("hi", surface.DisplayTextFor(entry));
    }

    [Fact]
    public void ImePreeditDrawsUnderlineRectSpanningPreeditRange()
    {
        var (tree, surface, host, _, _, _, _) = CreateField("hi");
        surface.Update(host);
        surface.Focus("root/field", UiInputModality.Pointer);

        using var atlas = new GlyphAtlas(Engine);
        var list = new UiInstanceList();
        var target = new UiPaintTarget(400, 200, 2.0, atlas, Surface: surface);

        static List<(float X, float Y, float W, float H)> CollectRects(UiInstanceList instances)
        {
            var rects = new List<(float, float, float, float)>();
            var f = instances.Instances;
            var u = MemoryMarshal.Cast<float, uint>(f);
            for (var i = 0; i < instances.Count; i++)
            {
                if ((UiPrimitive)(u[i * 32 + 20] & 0xFF) == UiPrimitive.Rect)
                {
                    rects.Add((f[i * 32], f[i * 32 + 1], f[i * 32 + 2], f[i * 32 + 3]));
                }
            }
            return rects;
        }

        // Before composition: only the caret rect (width 3px at 2x scale), no horizontal 1-logical-px underline.
        tree.Paint(list, target);
        var idleRects = CollectRects(list);
        Assert.DoesNotContain(idleRects, r => r.H <= 2.1f && r.W > 5f);

        // Active preedit emits a 1-logical-px (2 device px at scale 2.0) underline spanning the preedit range.
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Start, "nihao", 2), host));
        tree.Paint(list, target);
        var composingRects = CollectRects(list);
        var underline = Assert.Single(composingRects, r => r.H <= 2.1f && r.W > 5f);
        Assert.Equal(2f, underline.H, 2);
        Assert.True(underline.X > 0f, "Underline should begin after committed prefix 'hi'.");

        // Cancelling removes the underline.
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Cancel, ""), host));
        tree.Paint(list, target);
        Assert.DoesNotContain(CollectRects(list), r => r.H <= 2.1f && r.W > 5f);
    }

    [Fact]
    public void ImeCompositionConsumesNonReleaseKeysWithoutFiringGlobalShortcuts()
    {
        var escapes = 0;
        var globals = new List<string>();
        var (_, surface, host, _, submits, _, _) = CreateField("hi", onEscape: () => escapes++);
        surface.KeyRouting = new UiKeyRouting(Global: (chord, _) => { globals.Add(chord); return true; });
        surface.Update(host);
        surface.Focus("root/field", UiInputModality.Pointer);

        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Start, "ni", 2), host));

        // Non-release keys are consumed while composing so neither editor global shortcuts nor game input react.
        Assert.True(surface.Dispatch(KeyDown("s", "KeyS", InputModifier.Control), host));
        Assert.True(surface.Dispatch(KeyDown("Enter", "Enter"), host));
        Assert.True(surface.Dispatch(KeyDown("Escape", "Escape"), host));
        Assert.True(surface.Dispatch(KeyDown("w", "KeyW"), host));
        Assert.Empty(globals);
        Assert.Empty(submits);
        Assert.Equal(0, escapes);

        // Key releases are not swallowed so held keys before composition cannot stick.
        Assert.False(surface.Dispatch(new KeyInputEvent("main", KeyPhase.Up, "KeyW", "w"), host));

        // Ending composition restores normal shortcut and submit handling.
        Assert.True(surface.Dispatch(new ImeInputEvent("main", ImePhase.Cancel, ""), host));
        Assert.True(surface.Dispatch(KeyDown("s", "KeyS", InputModifier.Control), host));
        Assert.Equal(["Ctrl+S"], globals);
    }

    [Fact]
    public void ClipboardWordEditEscapeRevertBlinkAndHorizontalScrollWork()
    {
        var (tree, surface, host, _, submits, _, setClock) = CreateField("alpha beta gamma", width: 40);
        var entry = tree.FindLayout("root/field")!;
        surface.Update(host);
        surface.Focus("root/field", UiInputModality.Pointer);

        // Single-line long text scrolls horizontally to reveal caret with CaretRoom=2.
        Assert.True(UiTree.TextScroll(tree, "root/field") > 0.0);

        // Blink: 530 ms off, 1060 ms on, >= 5000 ms stays lit and returns false.
        setClock(0);
        Assert.True(surface.Update(host));
        Assert.True(surface.State.CaretVisible);
        setClock(530);
        Assert.True(surface.Update(host));
        Assert.False(surface.State.CaretVisible);
        setClock(5000);
        Assert.False(surface.Update(host));
        Assert.True(surface.State.CaretVisible);

        // Ctrl+Backspace deletes trailing word "gamma".
        surface.Dispatch(KeyDown("Backspace", "Backspace", InputModifier.Control), host);
        Assert.Equal("alpha beta ", surface.DisplayTextFor(entry));

        // Ctrl+A / Ctrl+C / Ctrl+X / Ctrl+V roundtrip.
        surface.Dispatch(KeyDown("a", "KeyA", InputModifier.Control), host);
        surface.Dispatch(KeyDown("c", "KeyC", InputModifier.Control), host);
        Assert.Equal("alpha beta ", host.ClipboardValue);
        surface.Dispatch(KeyDown("x", "KeyX", InputModifier.Control), host);
        Assert.Equal("", surface.DisplayTextFor(entry));
        surface.Dispatch(KeyDown("v", "KeyV", InputModifier.Control), host);
        Assert.Equal("alpha beta ", surface.DisplayTextFor(entry));

        // Enter submits single-line field.
        surface.Dispatch(KeyDown("Enter", "Enter"), host);
        Assert.Equal(["alpha beta "], submits);

        // Escape reverts to initial text and leaves focus.
        surface.Dispatch(KeyDown("Escape", "Escape"), host);
        Assert.Null(surface.State.FocusedId);
        Assert.Equal("alpha beta gamma", UiTextSession.FieldText(tree, entry));
    }

    [Fact]
    public void HomeStaysAtTheStartOfTheDisplayedWrappedLine()
    {
        var (_, surface, host, _, _, _, _) = CreateField("WWWWWW", multiline: true, width: 30, height: 90);
        surface.Focus("root/field", UiInputModality.Pointer);
        surface.Dispatch(KeyDown("Home"), host);
        var lineStart = surface.State.Caret;
        Assert.InRange(lineStart, 1, 5);
        surface.Dispatch(KeyDown("Home"), host);
        Assert.Equal(lineStart, surface.State.Caret);
    }

    [Fact]
    public void EndStaysOnAnEmptyLineBetweenNewlines()
    {
        var (_, surface, host, _, _, _, _) = CreateField("a\n\nb", multiline: true, height: 90);
        surface.Focus("root/field", UiInputModality.Pointer);
        surface.Dispatch(KeyDown("ArrowUp"), host);
        Assert.Equal(2, surface.State.Caret);
        surface.Dispatch(KeyDown("End"), host);
        Assert.Equal(2, surface.State.Caret);
    }

    [Fact]
    public void DoubleClickSelectsWordTripleClickSelectsAllAndMultilineHandlesLines()
    {
        var (tree, surface, host, _, _, _, setClock) = CreateField("one two three", width: 200);
        var entry = tree.FindLayout("root/field")!;
        surface.Update(host);

        // Triple click sequence within 400 ms & 4 px.
        setClock(10);
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, 12, 12, 0, 1), host);
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, 12, 12, 0, 0), host);
        setClock(100);
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, 12, 12, 0, 1), host);
        Assert.Equal((0, 3), surface.State.Selection);
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, 12, 12, 0, 0), host);
        setClock(200);
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, 12, 12, 0, 1), host);
        Assert.Equal((0, 13), surface.State.Selection);

        // Multiline Enter inserts newline and ArrowUp moves to previous line.
        var (mtree, msurf, mhost, _, msubmits, _, _) = CreateField("ab", multiline: true, width: 200, height: 80);
        var mentry = mtree.FindLayout("root/field")!;
        msurf.Focus("root/field", UiInputModality.Pointer);
        msurf.Dispatch(KeyDown("Enter", "Enter"), mhost);
        msurf.Dispatch(new TextInputEvent("main", "cd"), mhost);
        Assert.Equal("ab\ncd", msurf.DisplayTextFor(mentry));
        Assert.Empty(msubmits);

        msurf.Dispatch(KeyDown("ArrowUp", "ArrowUp"), mhost);
        Assert.True(msurf.State.Caret <= 2);

        // Ctrl+Enter submits multiline field.
        msurf.Dispatch(KeyDown("Enter", "Enter", InputModifier.Control), mhost);
        Assert.Equal(["ab\ncd"], msubmits);
    }

    /// <summary>An inline edit of <c>value</c> in a Portal, which is closed while <c>open</c> is false.</summary>
    private sealed class PortalField
    {
        private readonly UiSurface _surface;
        private readonly UiTree _tree;
        public string Value { get; set; } = "old";
        public List<string> Committed { get; } = [];
        private bool _open = true;

        public PortalField()
        {
            _tree = new UiTree(_ => new UiNode
            {
                Key = "root",
                Style = new UiStyle { Width = 400, Height = 200 },
                Children = !_open ? [] :
                [
                    new UiNode
                    {
                        Key = "popover",
                        Portal = new UiPortal(UiLayer.Overlay, OnDismiss: _ => _open = false),
                        Style = new UiStyle { Width = 200, Height = 60 },
                        Children =
                        [
                            new UiNode
                            {
                                Key = "field",
                                Style = new UiStyle { Width = 180, Height = 30 },
                                TextInput = new UiTextInput
                                {
                                    Value = Value,
                                    Style = new TextStyle("ui", 12, 16),
                                    OnCommit = text =>
                                    {
                                        Committed.Add(text);
                                        return true;
                                    },
                                },
                            },
                        ],
                    },
                ],
            }, 400, 200);
            _surface = new UiSurface(_tree);
            Frame();
            _surface.Focus(_tree.FindKey("field")!.Id);
            _surface.Dispatch(new TextInputEvent("main", "new"));
            Frame();
        }

        public string Shown => _surface.DisplayTextFor(_tree.FindKey("field")!);

        public void Frame()
        {
            _tree.Invalidate();
            _tree.Build();
            _tree.Layout(Engine);
            _surface.Update();
        }

        public void Escape() => _surface.Dispatch(KeyDown("Escape"));

        public void PressOutside() =>
            _surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 1, 390.0, 190.0, 0, 1));
    }

    [Fact]
    public void EscapeThatClosesTheOverlayOfAnInlineEditCommitsNothing()
    {
        var field = new PortalField();
        field.Escape();
        field.Frame();
        field.Frame();
        Assert.Empty(field.Committed);
    }

    [Fact]
    public void APressOutsideTheOverlayOfAnInlineEditCommitsItsDraftOnce()
    {
        var field = new PortalField();
        field.PressOutside();
        field.Frame();
        field.Frame();
        Assert.Equal(["new"], field.Committed);
    }

    [Fact]
    public void AValueThatChangesUnderAnInlineEditLeavesTheDraftAlone()
    {
        var field = new PortalField { Value = "changed meanwhile" };
        field.Frame();
        Assert.Equal("new", field.Shown);
        field.PressOutside();
        field.Frame();
        Assert.Equal(["new"], field.Committed);
    }
}
