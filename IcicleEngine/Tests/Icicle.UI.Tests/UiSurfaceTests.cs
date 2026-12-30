using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.UI.Tests;

public sealed class UiSurfaceTests
{
    private static PointerInputEvent Ptr(PointerPhase phase, double x, double y, int button = 0, int buttons = 0, InputModifier mods = InputModifier.None, double? dx = null, double? dy = null) =>
        new("main", phase, 0, x, y, button, buttons, mods, dx, dy);

    private static KeyInputEvent Key(KeyPhase phase, string key, string code = "", InputModifier mods = InputModifier.None, bool repeat = false) =>
        new("main", phase, code, key, repeat, mods);

    // --- Hit testing: InRoundedBox, HitSlop, PointerEvents.None, Bubbling + Stop ---

    [Fact]
    public void PickingRespectsRoundedCornersHitSlopPointerEventsNoneAndBubblingStop()
    {
        var downLog = new List<string>();
        var stopAtChild = false;
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            OnPointerDown = e => downLog.Add(e.NodeId),
            Children =
            [
                new UiNode
                {
                    Key = "rounded",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = 10,
                        Top = 10,
                        Width = 40,
                        Height = 40,
                        Radius = 20,
                        Background = UiColor.White,
                    },
                    OnPointerDown = e =>
                    {
                        downLog.Add(e.NodeId);
                        if (stopAtChild) e.Stop();
                    },
                },
                new UiNode
                {
                    Key = "sloppy",
                    HitSlop = 6,
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = 100,
                        Top = 10,
                        Width = 10,
                        Height = 40,
                        Background = UiColor.White,
                    },
                },
                new UiNode
                {
                    Key = "ghost",
                    PointerEvents = UiPointerEvents.None,
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = 10,
                        Top = 10,
                        Width = 40,
                        Height = 40,
                        Background = UiColor.Black,
                    },
                },
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree);

        // Corner (11, 11) is outside circle of radius 20 centered at (30, 30); center hits rounded (ghost is pointerEvents=none).
        Assert.Equal("root", surface.Pick(11, 11)?.Id);
        Assert.Equal("root/rounded", surface.Pick(30, 30)?.Id);
        // HitSlop extends left edge from 100 to 94.
        Assert.Equal("root/sloppy", surface.Pick(95, 20)?.Id);
        Assert.Equal("root", surface.Pick(93, 20)?.Id);

        // Bubbling reaches root unless Stop() is called.
        surface.Dispatch(Ptr(PointerPhase.Down, 30, 30, 0, 1));
        surface.Dispatch(Ptr(PointerPhase.Up, 30, 30, 0, 0));
        Assert.Equal(["root/rounded", "root"], downLog);

        downLog.Clear();
        stopAtChild = true;
        surface.Dispatch(Ptr(PointerPhase.Down, 30, 30, 0, 1));
        Assert.Equal(["root/rounded"], downLog);
    }

    // --- Capture, PointerLock, Multi-Click ---

    [Fact]
    public void CapturePointerLockEscapeCancelAndMultiClickWork()
    {
        var clock = 0.0;
        var host = new FakeHostInput();
        var clicks = new List<int>();
        var cancelled = 0;
        var dragDeltas = new List<(double Dx, double Dy)>();
        var requestLock = false;

        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 200, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "btn",
                    Role = UiRole.Button,
                    Style = new UiStyle { Width = 100, Height = 40 },
                    OnPointerDown = e =>
                    {
                        if (requestLock) e.Capture(pointerLock: true);
                    },
                    OnDrag = e => dragDeltas.Add((e.Dx, e.Dy)),
                    OnClick = e => clicks.Add(e.ClickCount),
                    OnPointerCancel = () => cancelled++,
                },
            ],
        }, 200, 200);
        tree.Layout();
        var surface = new UiSurface(tree, new UiSurfaceOptions(Now: () => clock));

        // Two clicks within 400 ms and 4 px -> clickCount 1, 2; third after > 400 ms -> 1; fourth > 4 px -> 1.
        surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, 0, 1), host);
        surface.Dispatch(Ptr(PointerPhase.Up, 20, 20, 0, 0), host);
        clock = 250;
        surface.Dispatch(Ptr(PointerPhase.Down, 22, 22, 0, 1), host);
        surface.Dispatch(Ptr(PointerPhase.Up, 22, 22, 0, 0), host);
        clock = 700;
        surface.Dispatch(Ptr(PointerPhase.Down, 22, 22, 0, 1), host);
        surface.Dispatch(Ptr(PointerPhase.Up, 22, 22, 0, 0), host);
        clock = 750;
        surface.Dispatch(Ptr(PointerPhase.Down, 30, 22, 0, 1), host);
        surface.Dispatch(Ptr(PointerPhase.Up, 30, 22, 0, 0), host);
        Assert.Equal([1, 2, 1, 1], clicks);

        // Pointer lock delivers relative dx/dy and releases on Escape cancel.
        requestLock = true;
        surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, 0, 1), host);
        Assert.Contains(("main", true), host.PointerLockHistory);
        surface.Dispatch(Ptr(PointerPhase.Move, 20, 20, 0, 1, dx: 15, dy: -7), host);
        Assert.Equal([(15.0, -7.0)], dragDeltas);
        Assert.True(surface.Dispatch(Key(KeyPhase.Down, "Escape", "Escape"), host));
        Assert.Equal(1, cancelled);
        Assert.Equal(("main", false), host.PointerLockHistory.Last());
    }

    [Fact]
    public void ReleasingAnotherButtonKeepsCaptureOfTheButtonThatStartedIt()
    {
        var host = new FakeHostInput();
        var log = new List<string>();
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 200, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "btn",
                    Role = UiRole.Button,
                    Style = new UiStyle { Width = 100, Height = 40 },
                    OnPointerDown = e => e.Capture(pointerLock: e.Button == 2),
                    OnCapturePress = e => log.Add($"press{e.Button}"),
                    OnPointerUp = e => log.Add($"up{e.Button}"),
                    OnClick = e => log.Add($"click{e.Button}"),
                    OnRightClick = e => log.Add($"right{e.Button}"),
                },
            ],
        }, 200, 200);
        tree.Layout();
        var surface = new UiSurface(tree);

        // Left press, right tap: the right release neither ends the capture nor clicks; the left release clicks once.
        surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, 0, 1), host);
        surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, 2, 3), host);
        surface.Dispatch(Ptr(PointerPhase.Up, 20, 20, 2, 1), host);
        Assert.True(surface.HoldsPointer);
        Assert.Equal(["press2"], log);
        surface.Dispatch(Ptr(PointerPhase.Up, 20, 20, 0, 0), host);
        Assert.False(surface.HoldsPointer);
        Assert.Equal(["press2", "up0", "click0"], log);

        // Pointer-locked right press, left tap: the lock and capture survive until the right release.
        log.Clear();
        surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, 2, 2), host);
        surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, 0, 3), host);
        surface.Dispatch(Ptr(PointerPhase.Up, 20, 20, 0, 2), host);
        Assert.True(surface.HoldsPointer);
        Assert.Equal(("main", true), host.PointerLockHistory.Last());
        Assert.Equal(["press0"], log);
        surface.Dispatch(Ptr(PointerPhase.Up, 20, 20, 2, 0), host);
        Assert.False(surface.HoldsPointer);
        Assert.Equal(("main", false), host.PointerLockHistory.Last());
        Assert.Equal(["press0", "up2", "right2"], log);
    }

    [Fact]
    public void OnlyTheLeftButtonClicks()
    {
        var log = new List<string>();
        var tree = new UiTree(new UiNode
        {
            Key = "btn",
            Role = UiRole.Button,
            Style = new UiStyle { Width = 100, Height = 40 },
            OnPointerDown = e => log.Add($"down{e.Button}"),
            OnPointerUp = e => log.Add($"up{e.Button}"),
            OnClick = e => log.Add($"click{e.Button}"),
        }, 200, 200);
        tree.Layout();
        var surface = new UiSurface(tree);

        foreach (var (button, bit) in new[] { (0, 1), (1, 4), (2, 2) })
        {
            surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, button, bit));
            surface.Dispatch(Ptr(PointerPhase.Up, 20, 20, button, 0));
        }
        Assert.Equal(["down0", "up0", "click0", "down1", "up1", "down2", "up2"], log);
    }

    [Fact]
    public void TabVisitsEachCompositeOnceAtItsRememberedSelectedOrFirstItemInPaintOrder()
    {
        static UiNode Item(string key, UiRole role, bool selected = false, bool disabled = false) => new()
        {
            Key = key,
            Role = role,
            States = new UiStates { Selected = selected, Disabled = disabled },
            Style = new UiStyle { Width = 30, Height = 20 },
        };
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { FlexDirection = FlexDirection.Column, Width = 300, Height = 400 },
            Children =
            [
                Item("b0", UiRole.Button),
                new UiNode
                {
                    Key = "bar",
                    Role = UiRole.Toolbar,
                    Style = new UiStyle { FlexDirection = FlexDirection.Row },
                    Children = [Item("t0", UiRole.Button, disabled: true), Item("t1", UiRole.Button), Item("t2", UiRole.Button)],
                },
                Item("b1", UiRole.Button),
                new UiNode
                {
                    Key = "list",
                    Role = UiRole.List,
                    Style = new UiStyle { FlexDirection = FlexDirection.Column },
                    Children =
                    [
                        Item("a", UiRole.ListItem),
                        Item("b", UiRole.ListItem, selected: true),
                        new UiNode
                        {
                            Key = "row",
                            Role = UiRole.ListItem,
                            Style = new UiStyle { FlexDirection = FlexDirection.Row, Height = 20 },
                            Children =
                            [
                                new UiNode
                                {
                                    Key = "tools",
                                    Role = UiRole.Toolbar,
                                    Style = new UiStyle { FlexDirection = FlexDirection.Row },
                                    Children = [Item("x", UiRole.Button), Item("y", UiRole.Button)],
                                },
                            ],
                        },
                    ],
                },
                Item("b2", UiRole.Button),
            ],
        }, 300, 400);
        tree.Layout();
        var surface = new UiSurface(tree);

        List<string?> Walk(bool back, int count)
        {
            var seen = new List<string?>();
            for (var i = 0; i < count; i++)
            {
                surface.Dispatch(Key(KeyPhase.Down, "Tab", "Tab", back ? InputModifier.Shift : InputModifier.None));
                seen.Add(surface.State.FocusedId);
            }
            return seen;
        }

        Assert.Equal(
            ["root/b0", "root/bar/t1", "root/b1", "root/list/b", "root/list/row/tools/x", "root/b2", "root/b0"],
            Walk(back: false, 7));
        Assert.Equal(
            ["root/b2", "root/list/row/tools/x", "root/list/b", "root/b1", "root/bar/t1", "root/b0", "root/b2"],
            Walk(back: true, 7));

        // Arrow keys move the roving item; Tab returns to it.
        surface.Focus("root/bar/t1", UiInputModality.Keyboard);
        surface.Dispatch(Key(KeyPhase.Down, "ArrowRight", "ArrowRight"));
        surface.Focus("root/list/a", UiInputModality.Keyboard);
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));
        Assert.Equal("root/list/row", surface.State.FocusedId);
        Assert.Equal(
            ["root/list/row/tools/x", "root/b2", "root/b0", "root/bar/t2", "root/b1", "root/list/row", "root/list/row/tools/x"],
            Walk(back: false, 7));
    }

    // --- HoverIntent & SafeTriangle ---

    [Fact]
    public void HoverIntentRespectsSafeTriangleTowardOpenSubmenu()
    {
        var clock = 0.0;
        var siblingFired = 0;
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "itemA",
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 0, Top = 0, Width = 100, Height = 30, Background = UiColor.White },
                    HoverIntent = new UiHoverIntent(100, () => { }, SafeTriangle: "root/submenu"),
                },
                new UiNode
                {
                    Key = "itemB",
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 0, Top = 30, Width = 100, Height = 30, Background = UiColor.White },
                    HoverIntent = new UiHoverIntent(100, () => siblingFired++),
                },
                new UiNode
                {
                    Key = "submenu",
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 100, Top = 0, Width = 100, Height = 120, Background = UiColor.White },
                },
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree, new UiSurfaceOptions(Now: () => clock));

        Assert.True(UiSurface.InSafeTriangle((80, 40), (50, 15), new LayoutRect(100, 0, 100, 120)));
        Assert.False(UiSurface.InSafeTriangle((10, 40), (50, 15), new LayoutRect(100, 0, 100, 120)));

        // Enter itemA at (50, 15), then move diagonally toward submenu across itemB at (80, 40).
        surface.Dispatch(Ptr(PointerPhase.Move, 50, 15));
        clock = 10;
        surface.Dispatch(Ptr(PointerPhase.Move, 80, 40));
        // Inside safe triangle: 150 ms (< 300 ms SubmenuGrace) does NOT fire itemB's 100 ms intent yet.
        clock = 150;
        Assert.True(surface.Update());
        Assert.Equal(0, siblingFired);

        // After SubmenuGrace (300 ms from lastMoveAt=10 -> 310), safe triangle releases and itemB timer starts at 310.
        clock = 320;
        Assert.True(surface.Update());
        Assert.Equal(0, siblingFired);
        clock = 430;
        surface.Update();
        Assert.Equal(1, siblingFired);
    }

    [Fact]
    public void HandlersRunUnderTheHandlerContextDuringDispatchAndUpdateOnly()
    {
        var clock = 0.0;
        var handlers = new SynchronizationContext();
        SynchronizationContext? clicked = null;
        SynchronizationContext? intended = null;
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 100, Height = 100 },
            Children =
            [
                new UiNode
                {
                    Key = "item",
                    Style = new UiStyle { Width = 100, Height = 30, Background = UiColor.White },
                    OnClick = _ => clicked = SynchronizationContext.Current,
                    HoverIntent = new UiHoverIntent(100, () => intended = SynchronizationContext.Current),
                },
            ],
        }, 100, 100);
        tree.Layout();
        var surface = new UiSurface(tree, new UiSurfaceOptions(Now: () => clock, HandlerContext: handlers));
        var outside = SynchronizationContext.Current;

        surface.Dispatch(Ptr(PointerPhase.Move, 50, 15));
        surface.Dispatch(Ptr(PointerPhase.Down, 50, 15, buttons: 1));
        surface.Dispatch(Ptr(PointerPhase.Up, 50, 15));
        clock = 200;
        surface.Update();

        Assert.Same(handlers, clicked);
        Assert.Same(handlers, intended);
        Assert.Same(outside, SynchronizationContext.Current);
    }

    // --- Panel focus scopes, CyclePanels, 7 Composites, Type-ahead, Shift+F10 ---

    [Fact]
    public void FocusScopesRememberPanelFocusCyclePanelsAndSupportRovingAndTypeAhead()
    {
        var clock = 0.0;
        var contextMenus = new List<(string NodeId, bool Keyboard)>();
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 400, Height = 300 },
            Children =
            [
                new UiNode
                {
                    Key = "p1",
                    Panel = "hierarchy",
                    Style = new UiStyle { FlexDirection = FlexDirection.Column, Width = 150, Height = 150 },
                    OnRightClick = e => contextMenus.Add((e.NodeId, e.Keyboard)),
                    Children =
                    [
                        new UiNode
                        {
                            Key = "list",
                            Role = UiRole.List,
                            Style = new UiStyle { FlexDirection = FlexDirection.Column, Width = 150, Height = 100 },
                            Children =
                            [
                                new UiNode { Key = "a", Role = UiRole.ListItem, Name = "Apple", Style = new UiStyle { Height = 20 } },
                                new UiNode { Key = "b", Role = UiRole.ListItem, Name = "Apricot", Style = new UiStyle { Height = 20 } },
                                new UiNode { Key = "c", Role = UiRole.ListItem, Name = "Banana", Style = new UiStyle { Height = 20 } },
                            ],
                        },
                        new UiNode { Key = "btn1", Role = UiRole.Button, Name = "Add", Style = new UiStyle { Height = 20 } },
                    ],
                },
                new UiNode
                {
                    Key = "p2",
                    Panel = "inspector",
                    Style = new UiStyle { FlexDirection = FlexDirection.Row, Width = 200, Height = 40 },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "tabs",
                            Role = UiRole.TabList,
                            Style = new UiStyle { FlexDirection = FlexDirection.Row },
                            Children =
                            [
                                new UiNode { Key = "t0", Role = UiRole.Tab, Name = "One", DefaultFocus = true, Style = new UiStyle { Width = 50, Height = 20 } },
                                new UiNode { Key = "t1", Role = UiRole.Tab, Name = "Two", Style = new UiStyle { Width = 50, Height = 20 } },
                            ],
                        },
                    ],
                },
            ],
        }, 400, 300);
        tree.Layout();
        var surface = new UiSurface(tree, new UiSurfaceOptions(Now: () => clock));

        // Focus list item 0, arrow down to item 1, Tab treats list as one stop -> btn1.
        surface.Focus("root/p1/list/a", UiInputModality.Keyboard);
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));
        Assert.Equal("root/p1/list/b", surface.State.FocusedId);

        // Type-ahead: "b" jumps to Banana; repeated "a" cycles Apple -> Apricot.
        clock = 100;
        surface.Dispatch(Key(KeyPhase.Down, "b", "KeyB"));
        Assert.Equal("root/p1/list/c", surface.State.FocusedId);
        clock = 800; // past KeyBurst (500 ms)
        surface.Dispatch(Key(KeyPhase.Down, "a", "KeyA"));
        Assert.Equal("root/p1/list/a", surface.State.FocusedId);
        clock = 900;
        surface.Dispatch(Key(KeyPhase.Down, "a", "KeyA"));
        Assert.Equal("root/p1/list/b", surface.State.FocusedId);

        // Shift+F10 triggers keyboard right-click on nearest handler.
        Assert.True(surface.Dispatch(Key(KeyPhase.Down, "F10", "F10", InputModifier.Shift)));
        Assert.Equal([("root/p1", true)], contextMenus);

        // Tab skips remaining list items to btn1.
        surface.Dispatch(Key(KeyPhase.Down, "Tab", "Tab"));
        Assert.Equal("root/p1/btn1", surface.State.FocusedId);

        // CyclePanels goes to p2 defaultFocus (t0); horizontal TabList wraps on ArrowLeft.
        Assert.True(surface.CyclePanels(back: false));
        Assert.Equal("inspector", surface.FocusedPanel());
        Assert.Equal("root/p2/tabs/t0", surface.State.FocusedId);
        surface.Dispatch(Key(KeyPhase.Down, "ArrowLeft", "ArrowLeft"));
        Assert.Equal("root/p2/tabs/t1", surface.State.FocusedId);

        // Cycling back restores remembered focus in p1 (btn1).
        Assert.True(surface.CyclePanels(back: true));
        Assert.Equal("root/p1/btn1", surface.State.FocusedId);
    }

    [Fact]
    public void GridCompositeSupports2DArrowNavigation()
    {
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 200, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "g",
                    Role = UiRole.Grid,
                    Style = new UiStyle { Width = 200, Height = 200 },
                    Children =
                    [
                        new UiNode { Key = "c0", Role = UiRole.GridCell, Style = new UiStyle { Position = PositionMode.Absolute, Left = 0, Top = 0, Width = 50, Height = 40 } },
                        new UiNode { Key = "c1", Role = UiRole.GridCell, Style = new UiStyle { Position = PositionMode.Absolute, Left = 60, Top = 0, Width = 50, Height = 40 } },
                        new UiNode { Key = "c2", Role = UiRole.GridCell, Style = new UiStyle { Position = PositionMode.Absolute, Left = 0, Top = 50, Width = 50, Height = 40 } },
                        new UiNode { Key = "c3", Role = UiRole.GridCell, Style = new UiStyle { Position = PositionMode.Absolute, Left = 60, Top = 50, Width = 50, Height = 40 } },
                    ],
                },
            ],
        }, 200, 200);
        tree.Layout();
        var surface = new UiSurface(tree);
        surface.Focus("root/g/c1");
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));
        Assert.Equal("root/g/c3", surface.State.FocusedId);
        surface.Dispatch(Key(KeyPhase.Down, "ArrowLeft", "ArrowLeft"));
        Assert.Equal("root/g/c2", surface.State.FocusedId);
    }

    /// <summary>100 numbered items, "a0", "b1" to "j9" and round again, at first with the focus on the first.</summary>
    private static (UiTree Tree, UiSurface Surface) VirtualNumbers(bool grid, bool labels = true)
    {
        static string NameOf(int i) => $"{(char)('a' + i % 10)}{i}";
        static UiNode Item(int i) => new() { Key = $"n{i}", Focusable = true, Name = NameOf(i) };
        Func<int, string>? label = labels ? NameOf : null;
        // A grid has three columns; both are 50 pixels from row to row and show four rows and a part of the fifth.
        var style = new UiStyle { Width = 170, Height = 240 };
        var tree = new UiTree(grid
            ? UiTree.VirtualGrid("items", 100, cellWidth: 50, cellHeight: 40, Item, gap: 10, style: style, label: label)
            : UiTree.VirtualList("items", 100, rowHeight: 50, Item, style: style, label: label), 170, 240);
        tree.Layout();
        var surface = new UiSurface(tree);
        surface.Focus("items/n0");
        return (tree, surface);
    }

    [Theory]
    [InlineData(false, "End", 99)]
    [InlineData(false, "PageDown PageDown", 6)]
    [InlineData(false, "End j", 9)]
    [InlineData(false, "e e", 14)]
    [InlineData(false, "e 1 4", 14)]
    [InlineData(false, "e x", 4)]
    [InlineData(false, "e 5 4", 54)]
    [InlineData(true, "ArrowRight PageDown", 10)]
    [InlineData(true, "ArrowRight PageDown PageDown PageUp", 10)]
    [InlineData(true, "ArrowDown ArrowDown ArrowLeft", 5)]
    [InlineData(true, "h 6 7", 67)]
    public void KeysAndTypedNamesReachItemsOfAVirtualListThatAreNotBuilt(bool grid, string keys, int focused)
    {
        var (tree, surface) = VirtualNumbers(grid);
        // All within one frame, so most of the items on the way are never built.
        foreach (var key in keys.Split(' ')) surface.Dispatch(Key(KeyPhase.Down, key, key));
        tree.Layout();
        surface.Update();

        Assert.Equal($"items/n{focused}", surface.State.FocusedId);
        var (list, item) = (tree.FindLayout("items")!, tree.FindLayout($"items/n{focused}")!);
        Assert.InRange(item.Y, list.Y, list.Y + list.Height - item.Height);
    }

    [Fact]
    public void AVirtualListThatShrinksBeforeTheItemIsBuiltForgetsIt()
    {
        var count = 100;
        var tree = new UiTree(_ => UiTree.VirtualList(
            "items", count, rowHeight: 50, static i => new UiNode { Key = $"n{i}", Focusable = true }, style: new UiStyle { Width = 170, Height = 240 }), 170, 240);
        tree.Layout();
        var surface = new UiSurface(tree);
        surface.Focus("items/n0");
        surface.Dispatch(Key(KeyPhase.Down, "End", "End"));
        count = 5;
        for (var frame = 0; frame < 2; frame++)
        {
            tree.Invalidate();
            tree.Layout();
            surface.Update();
        }

        surface.Focus("items/n1");
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));

        Assert.Equal("items/n2", surface.State.FocusedId);
    }

    [Fact]
    public void TypedLettersPassAVirtualListWithoutLabels()
    {
        var (_, surface) = VirtualNumbers(grid: false, labels: false);
        Assert.False(surface.Dispatch(Key(KeyPhase.Down, "e", "KeyE")));
        Assert.Equal("items/n0", surface.State.FocusedId);
    }

    // --- Strict keyboard dispatch order, standalone Alt, overlay dismiss/cutoff, modal Tab trap ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReturningFromSubmenuKeepsTheParentMenusPanel(bool replaceChild)
    {
        static UiNode Menu(string key) => new()
        {
            Key = key, Role = UiRole.Menu, Portal = new UiPortal(UiLayer.Overlay),
            Children = [new UiNode { Key = "item", Role = UiRole.MenuItem, Focusable = true }],
        };

        var showChild = true;
        var tree = new UiTree(_ => new UiNode
        {
            Key = "root", Panel = "editor",
            Children = showChild ? [Menu("main"), Menu("child")] : [Menu("main")],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree);
        surface.Focus("root/main/item", UiInputModality.Pointer);
        surface.Focus("root/child/item", UiInputModality.Pointer);
        Assert.Equal("root/child/item", surface.State.FocusedId);
        if (replaceChild)
        {
            showChild = false;
            tree.Invalidate();
            tree.Layout();
        }
        surface.Focus("root/main/item", UiInputModality.Pointer);
        if (replaceChild)
        {
            showChild = true;
            tree.Invalidate();
            tree.Layout();
        }
        Assert.Equal("root/main/item", surface.State.FocusedId);
        Assert.Equal("editor", surface.FocusedPanel());
    }

    [Fact]
    public void ClosingAMenuRestoresFocusWhenTheOpeningRowWasReplaced()
    {
        var row = "old";
        var showMenu = true;
        var tree = new UiTree(_ => new UiNode
        {
            Key = "root",
            Children =
            [
                new UiNode { Key = row, Role = UiRole.Button, Focusable = true },
                ..(showMenu ? new[] { new UiNode { Key = "menu", Portal = new UiPortal(UiLayer.Overlay), Focusable = true } } : []),
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree);
        surface.Focus("root/old");
        row = "replacement";
        tree.Invalidate();
        tree.Layout();
        surface.Focus("root/menu");
        surface.Update();
        Assert.Equal("root/menu", surface.State.FocusedId);

        showMenu = false;
        tree.Invalidate();
        tree.Layout();
        surface.Update();
        Assert.Equal("root/replacement", surface.State.FocusedId);
    }

    [Fact]
    public void KeyboardDispatchFollowsStrictOrderAndOverlayDismissRules()
    {
        var trace = new List<string>();
        var showOverlay = true;
        var modal = false;
        var dismissed = new List<UiDismissReason>();

        var tree = new UiTree(_ => new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "panel",
                    Panel = "viewport",
                    Style = new UiStyle { Width = 200, Height = 100 },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "btn",
                            Role = UiRole.Button,
                            Style = new UiStyle { Width = 80, Height = 24 },
                            OnKeyDown = e =>
                            {
                                trace.Add($"node:{e.Chord}");
                                if (e.Chord == "Ctrl+K") e.Stop();
                            },
                        },
                    ],
                },
                ..(showOverlay
                    ? new[]
                    {
                        new UiNode
                        {
                            Key = "ov",
                            Style = new UiStyle { Left = 10, Top = 10, Width = 100, Height = 60 },
                            Portal = new UiPortal(UiLayer.Overlay, Modal: modal, OnDismiss: r => dismissed.Add(r)),
                            Children =
                            [
                                new UiNode { Key = "m0", Role = UiRole.Button, Style = new UiStyle { Width = 50, Height = 20 } },
                            ],
                        },
                    }
                    : []),
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree)
        {
            KeyRouting = new UiKeyRouting(
                Panel: (chord, panel, _) =>
                {
                    trace.Add($"panel:{panel}:{chord}");
                    return chord == "P";
                },
                Global: (chord, _) =>
                {
                    trace.Add($"global:{chord}");
                    return chord is "G" or "Alt";
                }),
        };

        // Open overlay swallows keys before panel/global routing.
        surface.Focus("root/panel/btn");
        Assert.True(surface.Dispatch(Key(KeyPhase.Down, "g", "KeyG")));
        Assert.Equal(["node:G"], trace);

        // Tab past end of non-modal overlay triggers Tab dismiss.
        surface.Focus("root/ov/m0");
        surface.Dispatch(Key(KeyPhase.Down, "Tab", "Tab"));
        Assert.Equal([UiDismissReason.Tab], dismissed);

        // Modal overlay traps Tab inside itself instead of dismissing.
        modal = true;
        tree.Invalidate();
        tree.Layout();
        surface.Focus("root/ov/m0");
        dismissed.Clear();
        surface.Dispatch(Key(KeyPhase.Down, "Tab", "Tab"));
        Assert.Empty(dismissed);
        Assert.Equal("root/ov/m0", surface.State.FocusedId);

        // Escape closes top overlay.
        Assert.True(surface.Dispatch(Key(KeyPhase.Down, "Escape", "Escape")));
        Assert.Equal([UiDismissReason.Escape], dismissed);

        // Remove overlay -> Update restores focus back to opener (btn) & panel/global routing run.
        showOverlay = false;
        tree.Invalidate();
        tree.Layout();
        surface.Update();
        Assert.Equal("root/panel/btn", surface.State.FocusedId);

        trace.Clear();
        Assert.True(surface.Dispatch(Key(KeyPhase.Down, "k", "KeyK", InputModifier.Control)));
        Assert.Equal(["node:Ctrl+K"], trace);

        trace.Clear();
        Assert.True(surface.Dispatch(Key(KeyPhase.Down, "p", "KeyP")));
        Assert.Equal(["node:P", "panel:viewport:P"], trace);

        trace.Clear();
        Assert.True(surface.Dispatch(Key(KeyPhase.Down, "g", "KeyG")));
        Assert.Equal(["node:G", "panel:viewport:G", "global:G"], trace);

        // Standalone Alt press+release synthesizes "Alt" shortcut.
        trace.Clear();
        surface.Dispatch(Key(KeyPhase.Down, "Alt", "AltLeft", InputModifier.Alt));
        Assert.True(surface.Dispatch(Key(KeyPhase.Up, "Alt", "AltLeft")));
        Assert.Contains("global:Alt", trace);
    }

    [Fact]
    public void AModalThatIsClosingLetsAClickThrough()
    {
        var clicks = 0;
        var tree = new UiTree(_ => new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode { Key = "btn", Role = UiRole.Button, Style = new UiStyle { Width = 80, Height = 24 }, OnClick = _ => clicks++ },
                new UiNode
                {
                    Key = "ov",
                    Style = new UiStyle { Left = 0, Top = 0, Width = 300, Height = 200 },
                    Portal = new UiPortal(UiLayer.Overlay, Modal: true),
                    // Its scrollbar lies over the button.
                    Children = [new UiNode { Key = "list", Style = new UiStyle { Width = 14, Height = 100, Overflow = OverflowMode.Scroll }, Children = [new UiNode { Key = "long", Style = new UiStyle { Height = 400 } }] }],
                },
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree);
        void Click()
        {
            surface.Dispatch(Ptr(PointerPhase.Down, 10, 10, buttons: 1));
            surface.Dispatch(Ptr(PointerPhase.Up, 10, 10));
        }

        Click();
        Assert.Equal(0, clicks);

        tree.Motion.Show("root/ov");
        Assert.True(tree.Motion.Presence("root/ov", open: false).Mounted);
        tree.Invalidate();
        tree.Layout();
        Assert.NotNull(tree.FindLayout("root/ov"));
        Click();
        Assert.Equal(1, clicks);
    }

    // --- Clipboard fallback, Drag & Drop, Edge Auto-Scroll, OS File Drop, Tooltips ---

    [Fact]
    public async Task ClipboardUsesHostAndFallsBackToMemoryOnError()
    {
        var tree = new UiTree(new UiNode(), 100, 100);
        tree.Layout();
        var surface = new UiSurface(tree);
        surface.Copy("local");
        Assert.Equal("local", await surface.PasteAsync());

        var host = new FakeHostInput { ClipboardValue = "from-host" };
        surface.Update(host);
        Assert.Equal("from-host", await surface.PasteAsync());

        host.ClipboardReader = _ => Task.FromException<string>(new IOException("denied"));
        Assert.Equal("local", await surface.PasteAsync());
    }

    [Fact]
    public void DragThresholdPreviewAutoScrollDropAndOsFileDropWork()
    {
        var clock = 0.0;
        var dropped = new List<(UiDragPayload Payload, UiDropEffect Effect)>();
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "src",
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 10, Top = 10, Width = 40, Height = 40, Background = UiColor.White },
                    Drag = new UiDrag(() => new UiDragPayload("entity", new JsonObject { ["id"] = 42 }, "Cube")),
                },
                new UiNode
                {
                    Key = "scrollTarget",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = 100,
                        Top = 0,
                        Width = 100,
                        Height = 100,
                        Overflow = OverflowMode.Scroll,
                        ScrollAxis = ScrollAxis.Y,
                        Background = UiColor.White,
                    },
                    Drop = new UiDrop(
                        Accept: (payload, _) => payload.Kind is "entity" or "files" ? UiDropEffect.Move : null,
                        OnDrop: (payload, _, effect) => dropped.Add((payload, effect))),
                    Children =
                    [
                        new UiNode { Key = "tall", Style = new UiStyle { Width = 80, Height = 500, FlexShrink = 0 } },
                    ],
                },
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree, new UiSurfaceOptions(Now: () => clock));

        // Moving <= 4 px does not start drag.
        surface.Dispatch(Ptr(PointerPhase.Down, 20, 20, 0, 1));
        surface.Dispatch(Ptr(PointerPhase.Move, 23, 20, 0, 1));
        Assert.Null(surface.State.Drag);

        // Moving > 4 px starts drag and mounts reserved ~drag portal.
        surface.Dispatch(Ptr(PointerPhase.Move, 150, 90, 0, 1));
        Assert.NotNull(surface.State.Drag);
        Assert.Equal("root/scrollTarget", surface.State.Drag!.TargetId);
        Assert.Equal(UiDropEffect.Move, surface.State.Drag.Effect);
        tree.Layout();
        Assert.NotNull(tree.FindLayout(UiTree.DragPreviewPortalId));
        Assert.Equal(UiLayer.Drag, tree.FindLayout(UiTree.DragPreviewPortalId)!.Layer);

        // Near bottom edge (y=90 in height=100 -> distance 10 < 24) auto-scrolls downward.
        clock = 50;
        Assert.True(surface.Update());
        Assert.True(tree.ScrollPosition("root/scrollTarget").Y > 0.0);

        // Release invokes OnDrop and clears ~drag portal.
        surface.Dispatch(Ptr(PointerPhase.Up, 150, 90, 0, 0));
        Assert.Null(surface.State.Drag);
        Assert.Single(dropped);
        Assert.Equal("entity", dropped[0].Payload.Kind);
        Assert.Equal(42, dropped[0].Payload.Data!["id"]!.GetValue<int>());

        // OS file drop wraps paths into kind: "files".
        Assert.True(surface.Dispatch(new DropInputEvent("main", 150, 50, ["/tmp/a.png", "/tmp/b.png"])));
        Assert.Equal(2, dropped.Count);
        Assert.Equal("files", dropped[1].Payload.Kind);
        Assert.Equal("a.png +1", dropped[1].Payload.Label);
        Assert.Equal(2, dropped[1].Payload.Data!["paths"]!.AsArray().Count);
    }

    [Fact]
    public void TooltipTimerMountsReservedTooltipPortalAfterDelayAndUsesWarmDelay()
    {
        var clock = 0.0;
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "a",
                    Role = UiRole.Button,
                    Tooltip = new UiTooltip("Tip A"),
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 10, Top = 10, Width = 50, Height = 24 },
                },
                new UiNode
                {
                    Key = "b",
                    Role = UiRole.Button,
                    Tooltip = new UiTooltip("Tip B"),
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 80, Top = 10, Width = 50, Height = 24 },
                },
            ],
        }, 300, 200)
        {
            TooltipView = tip => new UiNode { Key = "body", Name = tip.Title, Style = new UiStyle { Width = 60, Height = 20 } },
        };
        tree.Layout();
        var surface = new UiSurface(tree, new UiSurfaceOptions(Now: () => clock));

        surface.Dispatch(Ptr(PointerPhase.Move, 20, 20));
        Assert.Equal("root/a", surface.State.TooltipId);
        Assert.Null(surface.State.ShownTooltipId);

        clock = 400;
        Assert.True(surface.Update());
        Assert.Null(surface.State.ShownTooltipId);

        clock = 500;
        surface.Update();
        Assert.Equal("root/a", surface.State.ShownTooltipId);
        tree.Layout();
        var tipPortal = tree.FindLayout(UiTree.TooltipPortalId);
        Assert.NotNull(tipPortal);
        Assert.Equal(UiLayer.Tooltip, tipPortal!.Layer);

        // Moving to B inside TooltipWarmWindow (1000 ms) opens after warm delay (150 ms).
        clock = 600;
        surface.Dispatch(Ptr(PointerPhase.Move, 90, 20));
        Assert.Null(surface.State.ShownTooltipId);
        clock = 750;
        surface.Update();
        Assert.Equal("root/b", surface.State.ShownTooltipId);
    }

    [Fact]
    public void OverlayDismissesOnOutsidePressAndWindowBlurAndImeBlocksEscape()
    {
        var dismissed = new List<UiDismissReason>();
        var baseClicks = 0;
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "bg",
                    Role = UiRole.Button,
                    Style = new UiStyle { Position = PositionMode.Absolute, Left = 200, Top = 10, Width = 80, Height = 40 },
                    OnClick = _ => baseClicks++,
                },
                new UiNode
                {
                    Key = "ov",
                    Style = new UiStyle { Left = 10, Top = 10, Width = 120, Height = 40 },
                    Portal = new UiPortal(UiLayer.Overlay, OnDismiss: dismissed.Add),
                    Children =
                    [
                        new UiNode
                        {
                            Key = "input",
                            Style = new UiStyle { Width = 100, Height = 24 },
                            TextInput = new UiTextInput { Value = "" },
                        },
                    ],
                },
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree);

        // During IME composition, Escape is consumed without dismissing the overlay.
        surface.Focus("root/ov/input");
        surface.Dispatch(new ImeInputEvent("main", ImePhase.Start, "a", 1));
        Assert.True(surface.Dispatch(Key(KeyPhase.Down, "Escape", "Escape")));
        Assert.Empty(dismissed);
        surface.Dispatch(new ImeInputEvent("main", ImePhase.Cancel, ""));

        // Left press outside overlay dismisses with Outside and swallows the press.
        Assert.True(surface.Dispatch(Ptr(PointerPhase.Down, 220, 20, 0, 1)));
        Assert.Equal([UiDismissReason.Outside], dismissed);
        Assert.Equal(0, baseClicks);

        // Window blur dismisses overlay with Blur.
        dismissed.Clear();
        surface.Dispatch(new FocusInputEvent("main", Focused: false));
        Assert.Equal([UiDismissReason.Blur], dismissed);
    }

    [Fact]
    public void APressInAModalDismissesOnlyWhatIsOpenAboveIt()
    {
        var told = new List<string>();
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                Overlay("below", 0),
                Overlay("dialog", 50, modal: true),
                Overlay("list", 100),
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree);

        Press(110);
        Assert.Equal(["click list"], told);
        told.Clear();
        Press(60);
        Assert.Equal(["dismiss list: Outside"], told);

        UiNode Overlay(string key, double top, bool modal = false) => new()
        {
            Key = key,
            Role = UiRole.Button,
            Style = new UiStyle { Position = PositionMode.Absolute, Left = 0, Top = top, Width = 100, Height = 40 },
            Portal = new UiPortal(UiLayer.Overlay, Modal: modal, OnDismiss: reason => told.Add($"dismiss {key}: {reason}")),
            OnClick = _ => told.Add($"click {key}"),
        };

        void Press(double y)
        {
            Assert.True(surface.Dispatch(Ptr(PointerPhase.Down, 10, y, 0, 1)));
            surface.Dispatch(Ptr(PointerPhase.Up, 10, y, 0, 0));
        }
    }

    [Fact]
    public void RemainingCompositeRolesSupportWrappingAndBothAxes()
    {
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "menu",
                    Role = UiRole.Menu,
                    Children =
                    [
                        new UiNode { Key = "m0", Role = UiRole.MenuItem },
                        new UiNode { Key = "m1", Role = UiRole.MenuItem, States = new UiStates { Disabled = true } },
                    ],
                },
                new UiNode
                {
                    Key = "rg",
                    Role = UiRole.RadioGroup,
                    Children =
                    [
                        new UiNode { Key = "r0", Role = UiRole.Radio },
                        new UiNode { Key = "r1", Role = UiRole.Radio },
                    ],
                },
                new UiNode
                {
                    Key = "tb",
                    Role = UiRole.Toolbar,
                    Children =
                    [
                        new UiNode { Key = "b0", Role = UiRole.Button },
                        new UiNode { Key = "b1", Role = UiRole.Button },
                    ],
                },
                new UiNode
                {
                    Key = "tr",
                    Role = UiRole.Tree,
                    Children =
                    [
                        new UiNode { Key = "t0", Role = UiRole.TreeItem },
                        new UiNode { Key = "t1", Role = UiRole.TreeItem },
                    ],
                },
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree);

        // Menu wraps vertically and stops on disabled MenuItem so its tooltip reason can be read.
        surface.Focus("root/menu/m0");
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));
        Assert.Equal("root/menu/m1", surface.State.FocusedId);
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));
        Assert.Equal("root/menu/m0", surface.State.FocusedId);

        // RadioGroup moves on both axes and wraps.
        surface.Focus("root/rg/r0");
        surface.Dispatch(Key(KeyPhase.Down, "ArrowRight", "ArrowRight"));
        Assert.Equal("root/rg/r1", surface.State.FocusedId);
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));
        Assert.Equal("root/rg/r0", surface.State.FocusedId);

        // Toolbar wraps horizontally.
        surface.Focus("root/tb/b0");
        surface.Dispatch(Key(KeyPhase.Down, "ArrowLeft", "ArrowLeft"));
        Assert.Equal("root/tb/b1", surface.State.FocusedId);

        // Tree clamps at ends (does not wrap).
        surface.Focus("root/tr/t1");
        surface.Dispatch(Key(KeyPhase.Down, "ArrowDown", "ArrowDown"));
        Assert.Equal("root/tr/t1", surface.State.FocusedId);
    }
}
