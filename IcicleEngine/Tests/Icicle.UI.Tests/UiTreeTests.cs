using System.Text.Json.Nodes;
using Icicle.Text;
using Icicle.UI.Icons;

namespace Icicle.UI.Tests;

public sealed class UiTreeTests
{
    private static readonly Lazy<TextEngine> SharedEngine =
        new(() => TextEngine.LoadAsync().GetAwaiter().GetResult());

    private static TextEngine Engine => SharedEngine.Value;

    // --- Roles & Focusability ---

    [Fact]
    public void RolesCoverAll23KindsWith11FocusableByDefault()
    {
        var allRoles = Enum.GetValues<UiRole>();
        Assert.Equal(23, allRoles.Length);

        var focusable = allRoles
            .Where(r => UiNodeHelpers.IsFocusable(new UiNode { Role = r }))
            .ToHashSet();
        Assert.Equal(11, focusable.Count);
        Assert.Contains(UiRole.Button, focusable);
        Assert.Contains(UiRole.Checkbox, focusable);
        Assert.Contains(UiRole.Radio, focusable);
        Assert.Contains(UiRole.Switch, focusable);
        Assert.Contains(UiRole.Slider, focusable);
        Assert.Contains(UiRole.Textbox, focusable);
        Assert.Contains(UiRole.ListItem, focusable);
        Assert.Contains(UiRole.TreeItem, focusable);
        Assert.Contains(UiRole.GridCell, focusable);
        Assert.Contains(UiRole.MenuItem, focusable);
        Assert.Contains(UiRole.Tab, focusable);

        Assert.False(UiNodeHelpers.IsFocusable(new UiNode { Role = UiRole.Button, States = new UiStates { Disabled = true } }));
        Assert.False(UiNodeHelpers.IsFocusable(new UiNode { Role = UiRole.Button, Visible = false }));
        Assert.True(UiNodeHelpers.IsFocusable(new UiNode { Role = UiRole.Group, Focusable = true }));
    }

    // --- Scale & UiStateStore sweep ---

    [Fact]
    public void ScaleMultipliesSystemScaleByClampedOwnScale()
    {
        var tree = new UiTree(new UiNode(), 800, 600, scale: 10.0);
        Assert.Equal(2.5, tree.Scale);
        tree.SetScale(0.1);
        Assert.Equal(0.5, tree.Scale);
        tree.SystemScale = 2.0;
        tree.SetScale(1.5);
        Assert.Equal(3.0, tree.Scale);
    }

    [Fact]
    public void StateStoreSweepsOnlyAfterTwoConsecutiveMissingLayouts()
    {
        var show = true;
        var tree = new UiTree(_ => new UiNode
        {
            Key = "root",
            Children = show ? [new UiNode { Key = "a" }] : [],
        }, 200, 200);
        tree.Layout();
        tree.State.Set("root/a", "draft", "hello");

        // Missing once: still retained.
        show = false;
        tree.Invalidate();
        tree.Layout();
        Assert.Equal("hello", tree.State.Get<string>("root/a", "draft"));

        // Re-appears: counter resets.
        show = true;
        tree.Invalidate();
        tree.Layout();
        show = false;
        tree.Invalidate();
        tree.Layout();
        Assert.Equal("hello", tree.State.Get<string>("root/a", "draft"));

        // Missing twice in a row: swept.
        tree.Invalidate();
        tree.Layout();
        Assert.Null(tree.State.Get<string>("root/a", "draft"));
    }

    // --- BuildBoundary ---

    [Fact]
    public void BuildBoundaryReusesSubtreeAndNestedBoundariesWhenDepsMatch()
    {
        var outerRuns = 0;
        var innerRuns = 0;
        var outerDep = 1;
        var innerDep = "a";
        var objRef = new object();

        var tree = new UiTree(ctx => ctx.Memo("outer", [outerDep, objRef], () =>
        {
            outerRuns++;
            return new UiNode
            {
                Key = "root",
                Name = $"o:{outerDep}",
                Children =
                [
                    ctx.Memo("inner", [innerDep], () =>
                    {
                        innerRuns++;
                        return new UiNode { Key = "child", Name = $"i:{innerDep}" };
                    }),
                ],
            };
        }));
        tree.CheckBoundaries = false;

        var first = tree.Root;
        Assert.Equal((1, 1), (outerRuns, innerRuns));

        // Unchanged deps reuse exact node instance and preserve nested cache.
        tree.Invalidate();
        var second = tree.Root;
        Assert.Same(first, second);
        Assert.Equal((1, 1), (outerRuns, innerRuns));

        // Changing outer dep rebuilds outer, still reuses inner.
        outerDep = 2;
        tree.Invalidate();
        var third = tree.Root;
        Assert.NotSame(first, third);
        Assert.Same(first.Children![0], third.Children![0]);
        Assert.Equal((2, 1), (outerRuns, innerRuns));

        // Different object reference invalidates outer.
        objRef = new object();
        tree.Invalidate();
        _ = tree.Root;
        Assert.Equal((3, 1), (outerRuns, innerRuns));
    }

    [Fact]
    public void BuildBoundaryRejectsDuplicateKeyInSameBuild()
    {
        var tree = new UiTree(ctx => new UiNode
        {
            Key = "root",
            Children =
            [
                ctx.Memo("dup", [1], () => new UiNode { Key = "a" }),
                ctx.Memo("dup", [2], () => new UiNode { Key = "b" }),
            ],
        });

        var ex = Assert.Throws<InvalidOperationException>(() => tree.Build());
        Assert.Contains("Build Boundary key \"dup\" is used twice in one build", ex.Message);
    }

    [Fact]
    public void BuildBoundaryCheckDetectsStaleOutputIgnoresHandlerDelegatesAndHonorsEnvVar()
    {
        var hidden = "v1";
        var clickVersion = 0;
        var tree = new UiTree(ctx => ctx.Memo("panel:inspector", [1], () => new UiNode
        {
            Key = "root",
            Name = hidden,
            OnClick = _ => clickVersion++,
        }));
        tree.CheckBoundaries = true;

        _ = tree.Root;

        // Fresh delegate instance with identical visible data does NOT throw.
        tree.Invalidate();
        _ = tree.Root;

        // Changing hidden state without updating deps throws stale exception with exact prefix.
        hidden = "v2";
        tree.Invalidate();
        var ex = Assert.Throws<InvalidOperationException>(() => tree.Build());
        Assert.StartsWith("Build Boundary \"panel:inspector\" is stale at ", ex.Message);
        Assert.Contains("name", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Also honors ICICLE_CHECK_BOUNDARIES environment variable automatically.
        var prev = Environment.GetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES");
        try
        {
            Environment.SetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES", "1");
            var label = "before";
            var envTree = new UiTree(ctx => ctx.Memo("panel:env", ["fixed"], () => new UiNode
            {
                Key = "root",
                Text = new UiText(label, new TextStyle("ui", 12, 16)),
            }));
            _ = envTree.Root;
            label = "after";
            envTree.Invalidate();
            var envEx = Assert.Throws<InvalidOperationException>(() => envTree.Build());
            Assert.StartsWith("Build Boundary \"panel:env\" is stale at ", envEx.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ICICLE_CHECK_BOUNDARIES", prev);
        }
    }

    [Fact]
    public void BuildBoundaryCheckDetectsStaleVirtualRow()
    {
        var rowLabel = "row-a";
        var tree = new UiTree(ctx => ctx.Memo("panel:list", [1], () => UiTree.VirtualList(
            key: "list",
            count: 3,
            rowHeight: 20,
            row: i => new UiNode { Key = $"r{i}", Name = i == 0 ? rowLabel : $"r{i}" },
            style: new UiStyle { Width = 100, Height = 60 })), 100, 60);
        tree.CheckBoundaries = true;
        tree.Layout();

        rowLabel = "row-b";
        tree.Invalidate();
        var ex = Assert.Throws<InvalidOperationException>(() => tree.Build());
        Assert.StartsWith("Build Boundary \"panel:list\" is stale at ", ex.Message);
        Assert.Contains("row 0", ex.Message);
    }

    [Fact]
    public void BuildBoundaryCheckCatchesStaleNestedBoundaryAndDuplicateSiblingKeyThrows()
    {
        var innerHidden = "x";
        var tree = new UiTree(ctx => ctx.Memo("outer", [1], () => new UiNode
        {
            Key = "root",
            Children =
            [
                ctx.Memo("inner", [1], () => new UiNode { Key = "k", Name = innerHidden }),
            ],
        }));
        tree.CheckBoundaries = true;
        _ = tree.Root;

        innerHidden = "y";
        tree.Invalidate();
        var ex = Assert.Throws<InvalidOperationException>(() => tree.Build());
        Assert.StartsWith("Build Boundary \"outer\" is stale at ", ex.Message);

        var dupTree = new UiTree(new UiNode
        {
            Key = "root",
            Children = [new UiNode { Key = "same" }, new UiNode { Key = "same" }],
        }, 100, 100);
        Assert.Throws<InvalidOperationException>(() => dupTree.Layout());
    }

    [Fact]
    public void WheelScrollsVerticallyShiftsHorizontallyAndSkipsScrollOnCtrl()
    {
        var wheelCount = 0;
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle
            {
                Width = 100,
                Height = 100,
                Overflow = OverflowMode.Scroll,
                ScrollAxis = ScrollAxis.Both,
            },
            OnWheel = _ => wheelCount++,
            Children = [new UiNode { Key = "big", Style = new UiStyle { Width = 400, Height = 400, FlexShrink = 0 } }],
        }, 100, 100)
        {
            ScrollT95 = 0,
        };
        tree.Layout();
        var root = tree.FindLayout("root")!;

        Assert.True(tree.Wheel(root, 10, 10, 0, -1, Icicle.Core.InputModifier.None));
        Assert.Equal(72.0, tree.ScrollPosition("root").Y);

        Assert.True(tree.Wheel(root, 10, 10, 0, -1, Icicle.Core.InputModifier.Shift));
        Assert.Equal(72.0, tree.ScrollPosition("root").X);

        // Ctrl delivers OnWheel without moving scroll position.
        Assert.True(tree.Wheel(root, 10, 10, 0, -1, Icicle.Core.InputModifier.Control));
        Assert.Equal(72.0, tree.ScrollPosition("root").Y);
        Assert.Equal(3, wheelCount);
    }

    // --- Layers & Portals ---

    [Fact]
    public void FiveUiLayersPaintInFixedOrderAndSameLayerOrdersByOpenSequence()
    {
        Assert.Equal(
            [UiLayer.Base, UiLayer.Overlay, UiLayer.Toast, UiLayer.Tooltip, UiLayer.Drag],
            UiTree.Layers);

        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 400, Height = 300 },
            Children =
            [
                new UiNode { Key = "drag", Portal = new UiPortal(UiLayer.Drag) },
                new UiNode { Key = "tip", Portal = new UiPortal(UiLayer.Tooltip) },
                new UiNode { Key = "toast", Portal = new UiPortal(UiLayer.Toast) },
                new UiNode { Key = "ov1", Portal = new UiPortal(UiLayer.Overlay) },
                new UiNode { Key = "ov2", Portal = new UiPortal(UiLayer.Overlay) },
                new UiNode { Key = "baseChild" },
            ],
        }, 400, 300);

        var list = tree.Layout();
        Assert.Equal(
            ["root", "root/baseChild", "root/ov1", "root/ov2", "root/toast", "root/tip", "root/drag"],
            list.Select(e => e.Id).ToArray());
    }

    [Fact]
    public void PlacePortalFlipsShiftsAndMatchesAnchorWidth()
    {
        // Fits below -> stays below.
        var (bx, by) = UiTree.PlacePortal(new LayoutRect(100, 100, 80, 24), 100, 40, 400, 300, UiPlacement.BottomStart);
        Assert.Equal((100.0, 128.0), (bx, by));

        // Near bottom edge -> flips above.
        var (fx, fy) = UiTree.PlacePortal(new LayoutRect(100, 260, 80, 24), 100, 40, 400, 300, UiPlacement.BottomStart);
        Assert.Equal((100.0, 216.0), (fx, fy));

        // Near right edge -> shifts inward by safe margin (8).
        var (sx, _) = UiTree.PlacePortal(new LayoutRect(350, 100, 40, 24), 100, 40, 400, 300, UiPlacement.BottomStart);
        Assert.Equal(292.0, sx);

        // Modal sets ModalFloor and MatchAnchorWidth widens portal to anchor width.
        var showAnchor = true;
        var dismissed = new List<UiDismissReason>();
        var tree = new UiTree(_ => new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 400, Height = 300 },
            Children =
            [
                ..(showAnchor
                    ? new[]
                    {
                        new UiNode
                        {
                            Key = "anchor",
                            Style = new UiStyle { Position = PositionMode.Absolute, Left = 50, Top = 40, Width = 120, Height = 24 },
                        },
                    }
                    : []),
                new UiNode
                {
                    Key = "menu",
                    Style = new UiStyle { Height = 60 },
                    Portal = new UiPortal(
                        UiLayer.Overlay,
                        Anchor: new UiPortalAnchor("root/anchor", UiPlacement.BottomStart, MatchAnchorWidth: true),
                        Modal: true,
                        OnDismiss: r => dismissed.Add(r)),
                },
            ],
        }, 400, 300);

        tree.Layout();
        var menu = tree.FindLayout("root/menu")!;
        Assert.Equal(120, menu.Width);
        Assert.Equal(50, menu.X);
        Assert.Equal(68, menu.Y);
        Assert.Equal(menu.TreeOrder, tree.ModalFloor);

        // Removing anchor triggers Anchor dismissal once (not repeated on next layout).
        showAnchor = false;
        tree.Invalidate();
        tree.Layout();
        Assert.Null(tree.FindLayout("root/menu"));
        Assert.Equal([UiDismissReason.Anchor], dismissed);
        tree.Layout();
        Assert.Single(dismissed);
    }

    // --- VirtualList & VirtualGrid ---

    [Fact]
    public void VirtualListAndGridBuildOnlyVisibleItemsPlusOverscanAndReLayoutOnce()
    {
        var builtRows = new List<int>();
        var listTree = new UiTree(UiTree.VirtualList(
            key: "list",
            count: 1000,
            rowHeight: 20,
            row: i =>
            {
                builtRows.Add(i);
                return new UiNode { Key = $"r{i}", Name = $"Row {i}" };
            },
            style: new UiStyle { Width = 200, Height = 100 }), 200, 100);

        listTree.Layout();
        // Visible 0..5 + default overscan 6 => rows 0..10 (11 rows), far fewer than 1000.
        Assert.Equal(11, builtRows.Distinct().Count());
        Assert.Equal(0, listTree.VirtualIndexOf("list/r0"));
        Assert.Equal(20000, listTree.FindLayout("list")!.ScrollHeight);

        listTree.ScrollTo("list", 0, 2000);
        listTree.Layout();
        Assert.Equal(100, listTree.VirtualIndexOf("list/r100"));
        Assert.Null(listTree.FindLayout("list/r0"));

        // VirtualGrid computes column count from width and gap, default overscan 2.
        var builtCells = new HashSet<int>();
        var gridTree = new UiTree(UiTree.VirtualGrid(
            key: "grid",
            count: 200,
            cellWidth: 50,
            cellHeight: 40,
            gap: 10,
            cell: i =>
            {
                builtCells.Add(i);
                return new UiNode { Key = $"c{i}" };
            },
            style: new UiStyle { Width = 170, Height = 90 }), 170, 90);

        gridTree.Layout();
        // floor((170 + 10) / (50 + 10)) = 3 columns; visible 2 rows + overscan 2 => 4 rows = 12 cells.
        Assert.Equal(12, builtCells.Count);
        var c1 = gridTree.FindLayout("grid/c1")!;
        Assert.Equal(60, c1.X);
        Assert.Equal(0, c1.Y);
        var c3 = gridTree.FindLayout("grid/c3")!;
        Assert.Equal(0, c3.X);
        Assert.Equal(50, c3.Y);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(2)]
    [InlineData(0)]
    public void AVirtualListThatShrinksShowsItsLastRowsInTheSameFrame(int left)
    {
        var count = 1000;
        var tree = new UiTree(
            _ => UiTree.VirtualList("list", count, 20, static i => new UiNode { Key = $"r{i}" }, style: new UiStyle { Width = 200, Height = 100 }), 200, 100);
        tree.Layout();
        tree.ScrollTo("list", 0, 10_000);
        tree.Layout();
        Assert.NotNull(tree.FindLayout("list/r500"));

        count = left;
        tree.Invalidate();
        tree.Layout();

        Assert.Equal(left, tree.PaintList.Count(static n => n.Node.Key!.StartsWith('r')));
        if (left > 0) Assert.Equal(Math.Min(100, left * 20), tree.FindLayout($"list/r{left - 1}") is { } last ? last.Y + last.Height : 0);
    }

    // --- Paint & Variants & DescribeUiTree ---

    [Fact]
    public void PaintSkipsWhenUnchangedAppliesVariantOrderAndRendersIconAndText()
    {
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle
            {
                Width = 200,
                Height = 60,
                FlexDirection = FlexDirection.Row,
                Background = new UiColor(0.1, 0.1, 0.1, 1),
            },
            Children =
            [
                new UiNode
                {
                    Key = "btn",
                    Role = UiRole.Button,
                    Transition = UiTransitionMode.None,
                    Style = new UiStyle
                    {
                        Width = 80,
                        Height = 30,
                        Background = new UiColor(0.2, 0.2, 0.2, 1),
                    },
                    Variants = new UiVariants
                    {
                        Hover = new UiPaintStyle { Background = new UiColor(0.4, 0.4, 0.4, 1) },
                        Press = new UiPaintStyle { Background = new UiColor(0.6, 0.6, 0.6, 1) },
                    },
                    Icon = UiIcons.Icon(IconName.Play, 16),
                },
                new UiNode
                {
                    Key = "lbl",
                    Text = new UiText("Go", new TextStyle("ui", 12, 16)),
                },
            ],
        }, 200, 60);

        var surface = new UiSurface(tree);
        using var atlas = new GlyphAtlas(Engine);
        var list = new UiInstanceList();
        var target = new UiPaintTarget(200, 60, 1.0, atlas, Surface: surface);

        Assert.True(tree.Paint(list, target).Changed);
        Assert.False(tree.Paint(list, target).Changed);

        // Hover repaints with Hover color without relayout.
        surface.Dispatch(new Icicle.Core.PointerInputEvent("main", Icicle.Core.PointerPhase.Move, 0, 10, 10, 0, 0));
        Assert.True(tree.Paint(list, target).Changed);
        // Instance 0 is root, instance 1 is btn.
        Assert.Equal(0.4f, list.Instances[32 + 8], 4);
    }

    [Fact]
    public void PaintCullsOffscreenQuadsButKeepsOverflowingChildrenAndPartialGlyphs()
    {
        using var atlas = new GlyphAtlas(Engine);
        var list = new UiInstanceList();
        var tile = new UiStyle
        {
            Position = PositionMode.Absolute, Left = 120, Top = 0, Width = 60, Height = 24,
            Background = UiColor.White,
        };
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Children = [new UiNode
            {
                Key = "offscreen", Style = tile,
                Text = new UiText("Hidden", new TextStyle("ui", 12, 16)),
                Children = [new UiNode
                {
                    Key = "edge", Style = tile with { Left = -25 },
                    Text = new UiText("MMMM", new TextStyle("ui", 16, 20)),
                }],
            }],
        }, 100, 30);
        var target = new UiPaintTarget(200, 60, 2, atlas);
        tree.Paint(list, target);
        Assert.Equal(3, tree.PaintList.Count);
        Assert.Equal(120, tree.FindLayout("root/offscreen")!.X);
        Assert.Equal(2, list.Count);
        Assert.Equal(190, list.Instances[0]);
        var glyph = list.Instances[UiInstanceList.FloatsPerInstance..];
        Assert.True(glyph[0] < 200 && glyph[0] + glyph[2] > 200);

        list.Rect(new DeviceRect(250, 0, 20, 20), Radii.Zero, UiColor.White);
        Assert.Equal(3, list.Count);
        tree.Paint(list, target with { Width = 400 });
        Assert.Equal(12, list.Count);
    }

    [Fact]
    public void StaticMenuBuildsWithTheNewLogicalSizeOnTheFirstPaintAfterResize()
    {
        using var atlas = new GlyphAtlas(Engine);
        var list = new UiInstanceList();
        var sizes = new List<(double, double)>();
        UiTree tree = null!;
        tree = new UiTree(_ =>
        {
            sizes.Add((tree.Width, tree.Height));
            return new UiNode { Key = "menu" };
        }, 960, 540);
        tree.Paint(list, new UiPaintTarget(960, 540, 1, atlas));
        var smaller = new UiPaintTarget(1448, 856, 2, atlas);
        tree.Paint(list, smaller);
        tree.Paint(list, smaller);
        Assert.Equal([(960d, 540d), (724d, 428d)], sizes);
    }

    [Fact]
    public void SharedAtlasKeepsPagesOfCachedPaintsAndRetriesDroppedGlyphsNextFrame()
    {
        static UiTree Label(string text) => new(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 40, Height = 30 },
            Text = new UiText(text, new TextStyle("ui", 20, 24)),
        }, 40, 30);

        using var atlas = new GlyphAtlas(Engine, new GlyphAtlasOptions(PageSize: 32, MaxPages: 1), _ => { });
        var a = Label("中");
        var b = Label("文");
        var listA = new UiInstanceList();
        var listB = new UiInstanceList();
        var target = new UiPaintTarget(40, 30, 1.0, atlas);

        // Frame 1: A fills the only page, so B's glyph is dropped.
        Assert.True(a.Paint(listA, target).Changed);
        Assert.True(b.Paint(listB, target).Changed);
        Assert.Equal(1, atlas.Dropped);
        atlas.NextFrame();

        // Frame 2: A's cached list is still drawn, so B retries but must not evict A's page.
        Assert.False(a.Paint(listA, target).Changed);
        Assert.True(b.Paint(listB, target).Changed);
        Assert.Equal(0, atlas.Evictions);
        atlas.NextFrame();

        // Frame 3: only B draws, so A's page is evicted and B's glyph appears.
        Assert.True(b.Paint(listB, target).Changed);
        Assert.Equal(1, atlas.Evictions);
        Assert.Equal(1, listB.Count);
        atlas.NextFrame();
        Assert.True(a.Paint(listA, target).Changed);
    }

    [Fact]
    public void DescribeUiTreeFoldsPureLayoutNodesAndSerializesJsonObject()
    {
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 300, Height = 200 },
            Children =
            [
                new UiNode
                {
                    Key = "wrapper",
                    Style = new UiStyle { FlexDirection = FlexDirection.Column },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "ok",
                            Role = UiRole.Button,
                            Name = "Save",
                            States = new UiStates { Selected = true },
                            Tooltip = new UiTooltip("Save file", Shortcut: "Ctrl+S"),
                            Style = new UiStyle { Width = 80, Height = 24 },
                        },
                    ],
                },
            ],
        }, 300, 200);
        tree.Layout();
        var surface = new UiSurface(tree);
        surface.Focus("root/wrapper/ok", UiInputModality.Keyboard);

        var described = UiTreeInfo.DescribeUiTree(surface);
        Assert.NotNull(described);
        Assert.Single(described);
        var btn = described[0];
        Assert.Equal("root/wrapper/ok", btn.Id);
        Assert.Equal(UiRole.Button, btn.Role);
        Assert.Equal("Save", btn.Name);
        Assert.Contains(UiNodeState.Focused, btn.States);
        Assert.Contains(UiNodeState.FocusVisible, btn.States);
        Assert.Contains(UiNodeState.Selected, btn.States);

        // Asking for a folded root keeps the asked id.
        var foldedRoot = UiTreeInfo.DescribeUiTree(surface, root: "root/wrapper");
        Assert.NotNull(foldedRoot);
        Assert.Equal("root/wrapper", foldedRoot[0].Id);
        Assert.Single(foldedRoot[0].Children!);

        // Unknown root returns null.
        Assert.Null(UiTreeInfo.DescribeUiTree(surface, root: "root/missing"));

        // JsonObject output matches RPC contract with zero reflection.
        var json = UiTreeInfo.DescribeUiTreeJson(surface);
        Assert.NotNull(json);
        Assert.Equal("main", json["surface"]!.GetValue<string>());
        var nodes = Assert.IsType<JsonArray>(json["nodes"]);
        var nodeObj = Assert.IsType<JsonObject>(nodes[0]);
        Assert.Equal("button", nodeObj["role"]!.GetValue<string>());
        Assert.Equal("base", nodeObj["layer"]!.GetValue<string>());
        Assert.Equal("Ctrl+S", nodeObj["tooltip"]!["shortcut"]!.GetValue<string>());
    }

    private readonly record struct PairDeps(int A, int B);

    [Fact]
    public void BuildBoundaryDiffsDeepPathsWithoutAllocatingPathsForEqualTrees()
    {
        static UiNode MakeClone(double width) => new()
        {
            Key = "panel",
            Style = new UiStyle { FlexDirection = FlexDirection.Column, Padding = 4 },
            Children =
            [
                new UiNode
                {
                    Key = "item",
                    Role = UiRole.Button,
                    Name = "Save",
                    Style = new UiStyle
                    {
                        Width = width,
                        Height = 24,
                        Background = new UiColor(0.2, 0.3, 0.4, 1.0),
                        Radius = Radii.All(4),
                    },
                    Variants = new UiVariants
                    {
                        Hover = new UiPaintStyle { Background = new UiColor(0.3, 0.4, 0.5, 1.0) },
                    },
                    States = new UiStates { Selected = false },
                    Text = new UiText("Save", new TextStyle("ui", 13, 18)),
                    OnClick = static _ => { },
                },
            ],
        };

        var cachedClone = MakeClone(80);
        var equalClone = MakeClone(80);
        var staleClone = MakeClone(96);
        var returnNode = cachedClone;
        var deps = new PairDeps(1, 2);
        var builds = 0;

        var tree = new UiTree(ctx => ctx.Memo("box", in deps, () =>
        {
            builds++;
            return returnNode;
        }))
        {
            CheckBoundaries = true,
        };

        // Initial build populates memo cache.
        tree.Build();
        Assert.Equal(1, builds);

        // Warm up diff path with equal (distinct-instance) clone.
        returnNode = equalClone;
        tree.Invalidate();
        tree.Build();
        Assert.Equal(2, builds);

        // Verify zero path-string allocations while structurally diffing equal trees.
        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                tree.Invalidate();
                tree.Build();
            }
        });
        Assert.True(allocated < 4096, $"Expected minimal allocations for 20 equal boundary diffs, got {allocated} bytes.");

        // Stale nested property still reports the exact dotted path.
        returnNode = staleClone;
        tree.Invalidate();
        var ex = Assert.Throws<InvalidOperationException>(() => tree.Build());
        Assert.Contains("Build Boundary \"box\" is stale at children.0.style.width:", ex.Message, StringComparison.Ordinal);

        // Changing value-type deps updates the boundary without error.
        deps = new PairDeps(1, 3);
        tree.Invalidate();
        tree.Build();
        Assert.Same(staleClone, tree.Root);
    }

    [Fact]
    public void UiStyleToLayoutStyleCachesWithoutBreakingEqualityOrWithCopies()
    {
        var styleA = new UiStyle { Width = 120, Height = 32, FlexGrow = 1.0 };
        var styleB = new UiStyle { Width = 120, Height = 32, FlexGrow = 1.0 };

        var layout1 = styleA.ToLayoutStyle();
        var layout2 = styleA.ToLayoutStyle();
        Assert.Same(layout1, layout2);
        Assert.Equal(styleB, styleA);
        Assert.Equal(styleB.GetHashCode(), styleA.GetHashCode());

        var noShrink1 = styleA.ToLayoutStyle(forceNoShrink: true);
        var noShrink2 = styleA.ToLayoutStyle(forceNoShrink: true);
        Assert.Same(noShrink1, noShrink2);
        Assert.Null(layout1.FlexShrink);
        Assert.Equal(0.0, noShrink1.FlexShrink);

        var explicitShrink = styleA with { FlexShrink = 2.0 };
        Assert.Same(explicitShrink.ToLayoutStyle(), explicitShrink.ToLayoutStyle(forceNoShrink: true));
        Assert.Equal(2.0, explicitShrink.ToLayoutStyle(forceNoShrink: true).FlexShrink);

        var mutated = styleA with { Width = 240 };
        Assert.NotSame(layout1, mutated.ToLayoutStyle());
        Assert.Equal(DimensionValue.Px(240), mutated.ToLayoutStyle().Width);
    }

    [Fact]
    public void LayoutWithoutLookupsDefersTheIndexAndKeepsHiddenState()
    {
        var children = Enumerable.Range(0, 2048).Select(i => new UiNode { Key = $"n{i}" }).ToArray();
        var tree = new UiTree(new UiNode { Key = "root", Children = children }, 400, 400);
        tree.Layout();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var current = tree.Layout();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(bytes < 512 * 1024, $"Layout of 2048 mounted siblings allocated {bytes} bytes.");
        Assert.Same(current[^1], tree.FindLayout("root/n2047"));
        Assert.Same(current[^1].Node, tree.FindNode("root/n2047"));

        var hidden = new UiNode { Key = "group", Visible = false, Children = children };
        var group = new UiTree(new UiNode { Key = "root", Children = [hidden] }, 400, 400);
        group.Layout();
        group.State.Set("root/group/n2047", "draft", "hello");
        group.Layout();
        group.Layout();
        Assert.Null(group.FindLayout("root/group/n2047"));
        Assert.Equal("hello", group.State.Get<string>("root/group/n2047", "draft"));
    }

    [Fact]
    public void RepaintingADynamicHeaderKeepsLayoutSnapshotsStableWithoutAllocatingEverySibling()
    {
        using var atlas = new GlyphAtlas(Engine);
        var list = new UiInstanceList();
        var width = 200;
        var group = new UiNode
        {
            Key = "group",
            Children = Enumerable.Range(0, 1024).Select(i => new UiNode { Key = $"n{i}", OnPointerMove = _ => { } }).ToArray(),
        };
        var tree = new UiTree(_ => new UiNode
        {
            Key = "root", Style = new UiStyle { Width = width, Height = 200 },
            Children = [new UiNode { Key = "header", Name = width.ToString() }, group],
        }, 400, 200);
        var surface = new UiSurface(tree);
        var target = new UiPaintTarget(400, 200, 1, atlas, Surface: surface);
        void Frame()
        {
            width++;
            tree.Invalidate();
            tree.Paint(list, target);
            surface.Update();
            Assert.Null(surface.Pick(-1, -1));
        }

        Frame();
        var old = tree.PaintList[^1];
        Assert.Same(tree.PaintList[2], old.Parent);
        Frame();
        var bytes = Allocations.Measure(Frame);
        var leaf = tree.FindLayout("root/group/n1023")!;
        Assert.Same(tree.PaintList[^1], leaf);
        Assert.Same(tree.FindKey("group"), leaf.Parent);
        Assert.Equal(width, leaf.Parent!.Parent!.Width);
        Assert.Equal(201, old.Parent!.Parent!.Width);
        Assert.True(bytes < 32768, $"A small header update allocated {bytes} bytes.");
    }

    [Fact]
    public void FirstPaintScratchDependsOnDepthInsteadOfSiblingCount()
    {
        using var atlas = new GlyphAtlas(Engine);
        var target = new UiPaintTarget(400, 400, 1, atlas);
        var children = Enumerable.Range(0, 2048).Select(_ => new UiNode()).ToArray();
        var root = new UiNode { Key = "root", Children = children };
        var list = new UiInstanceList();
        var tree = new UiTree(root, 400, 400);
        tree.Layout(Engine);

        var before = GC.GetAllocatedBytesForCurrentThread();
        tree.Paint(list, target);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Empty(list.Batches);
        Assert.True(bytes < 65536, $"First paint with 2048 empty siblings allocated {bytes} bytes.");
    }

    [Fact]
    public void PaintInheritsColorWithLowAllocationsAndUpdatesPaintListIdentity()
    {
        using var engine = TextEngine.Create(new NativeTextBackend());
        using var atlas = new GlyphAtlas(engine);
        var grad = UiGradient.Linear(90, [new UiColorStop(0.0, new UiColor(0.2, 0.3, 0.4, 1.0)), new UiColorStop(1.0, new UiColor(0.5, 0.6, 0.7, 1.0))], UiGradientSpace.Oklab);
        var tileStyle = new UiStyle { Width = 10, Height = 10, Background = grad };
        var children = new List<UiNode>(202)
        {
            new()
            {
                Key = "stroke",
                Style = new UiStyle { Width = 20, Height = 20 },
                VectorPaths = [new UiVectorStroke([(0, 0), (10, 10)])],
            },
            new()
            {
                Key = "input",
                Style = new UiStyle { Width = 60, Height = 20 },
                TextInput = new UiTextInput { Value = "abc" },
            },
        };
        for (var i = 0; i < 200; i++)
        {
            children.Add(new UiNode { Key = $"tile-{i}", Style = tileStyle });
        }

        var root = new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 400, Height = 400, Color = new UiColor(0.1, 0.8, 0.3, 1.0), FlexWrap = FlexWrap.Wrap },
            Children = children,
        };
        var tree = new UiTree(root, 400, 400);
        var list = new UiInstanceList();

        var firstList = tree.Layout(engine);
        var secondList = tree.Layout(engine);
        var thirdList = tree.Layout(engine);
        Assert.NotSame(firstList, secondList);
        Assert.NotSame(secondList, thirdList);
        Assert.NotSame(firstList, thirdList);

        // Warm up Paint and instance list backing buffers.
        tree.Paint(list, new UiPaintTarget(400, 400, 1.0, atlas, Clear: new UiColor(0, 0, 0, 1)));
        Assert.True(list.Clips.Length > 0, "Expected single-line TextInput to register its own clip.");

        // Repaint with a different clear color each run so PaintInto runs without triggering layout.
        var repaint = 0;
        var alloc = Allocations.Measure(() =>
        {
            var c = 0.05 + 0.01 * ++repaint;
            tree.Paint(list, new UiPaintTarget(400, 400, 1.0, atlas, Clear: new UiColor(c, c, c, 1)));
        });
        Assert.True(alloc < 8192, $"Expected low per-paint allocations without style clones/closures/gradient copies, got {alloc} bytes.");
    }

    [Fact]
    public void IconRepaintReusesResolvedIconGlyphsWithoutQueryingTheTextBackend()
    {
        var backend = new CountingTextBackend();
        var engine = TextEngine.Create(backend);
        var icons = new UiNode[50];
        for (var i = 0; i < icons.Length; i++)
        {
            icons[i] = new UiNode
            {
                Style = new UiStyle { Width = 16, Height = 16 },
                Icon = UiIcons.Icon(i % 2 == 0 ? IconName.Play : IconName.Pause, 16),
            };
        }
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 800, Height = 16, FlexDirection = FlexDirection.Row },
            Children = icons,
        }, 800, 16);
        using var atlas = new GlyphAtlas(engine);
        var target = new UiPaintTarget(800, 16, 1.0, atlas);
        var first = new UiInstanceList();
        Assert.True(tree.Paint(first, target).Changed);
        Assert.Equal(50, first.Count);

        backend.Calls = 0;
        var second = new UiInstanceList();
        Assert.True(tree.Paint(second, target).Changed);
        Assert.Equal(first.Instances.ToArray(), second.Instances.ToArray());
        Assert.Equal(0, backend.Calls);
    }

    private sealed class CountingTextBackend : ITextRasterBackend
    {
        private readonly NativeTextBackend _inner = new();

        public int Calls { get; set; }

        public string Version => _inner.Version;
        public string BackendSha256 => _inner.BackendSha256;
        public int LoadFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting) => _inner.LoadFace(bytes, index, hinting);
        public void UnloadFace(int face) => _inner.UnloadFace(face);
        public int GetInstance(int face, float wght, float opsz)
        {
            Calls++;
            return _inner.GetInstance(face, wght, opsz);
        }
        public ShapedGlyph[] Shape(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang) =>
            _inner.Shape(inst, utf16, features, script, lang);
        public int GlyphFor(int inst, uint codePoint)
        {
            Calls++;
            return _inner.GlyphFor(inst, codePoint);
        }
        public uint ScriptFor(uint codePoint) => _inner.ScriptFor(codePoint);
        public FontMetrics GetMetrics(int inst) => _inner.GetMetrics(inst);
        public RasterizedGlyph Rasterize(int inst, uint glyphId, uint size26_6, uint bin) => _inner.Rasterize(inst, glyphId, size26_6, bin);
        public ProbeVerdict ProbeFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting, uint? testCodePoint = null) =>
            _inner.ProbeFace(bytes, index, hinting, testCodePoint);
    }
}
