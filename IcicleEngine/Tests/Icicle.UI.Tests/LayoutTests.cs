using Icicle.UI;

namespace Icicle.UI.Tests;

public sealed class LayoutTests
{
    private static LayoutMeasure Words(string text)
    {
        var list = text.Split(' ');
        List<double> Lines(double width)
        {
            var outLines = new List<double>();
            foreach (var word in list)
            {
                var last = outLines.Count - 1;
                var joined = last >= 0 ? outLines[last] + 10.0 + word.Length * 10.0 : double.NaN;
                if (joined <= width)
                {
                    outLines[last] = joined;
                }
                else
                {
                    outLines.Add(word.Length * 10.0);
                }
            }
            return outLines;
        }

        return (width, mode) =>
        {
            var at = mode switch
            {
                MeasureMode.MinContent => list.Max(w => w.Length * 10.0),
                MeasureMode.MaxContent => double.PositiveInfinity,
                _ => width ?? double.PositiveInfinity,
            };
            var laid = Lines(at);
            var widest = laid.Max();
            return (mode == MeasureMode.Exact && width.HasValue ? width.Value : widest, laid.Count * 10.0);
        };
    }

    [Fact]
    public void ARowIsAsHighAsTextThatIsLeftOnlyAPartOfItsWidth()
    {
        static LayoutNode Row(double text) => new()
        {
            Style = new LayoutStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center },
            Children =
            [
                new LayoutNode
                {
                    Style = new LayoutStyle { Width = DimensionValue.Percent(text), FlexShrink = 0, FlexDirection = FlexDirection.Row },
                    Children =
                    [
                        new LayoutNode { Style = new LayoutStyle { FlexGrow = 1, MinWidth = 0 }, Measure = Words("aaa bbb ccc") },
                        new LayoutNode { Style = new LayoutStyle { Width = 20, Height = 5, FlexShrink = 0 } },
                    ],
                },
                new LayoutNode { Style = new LayoutStyle { FlexGrow = 1, Height = 10 } },
            ],
        };

        // 100 and 80 for "aaa bbb ccc" (110), 40 for one word after another, and room for all of it.
        var root = Layout.ComputeLayout(
            new LayoutNode { Style = new LayoutStyle { Width = 200, FlexDirection = FlexDirection.Column, AlignItems = AlignItems.Stretch }, Children = [Row(50), Row(30), Row(70)] }, 200, 500);
        Assert.Equal([20.0, 30.0, 10.0], root.Children.Select(static r => r.Height));
        Assert.Equal([0.0, 20.0, 50.0], root.Children.Select(static r => r.Y));
        // The part with the text is as high as its text, not as if it had a share of its share.
        Assert.Equal([20.0, 30.0, 10.0], root.Children.Select(static r => r.Children[0].Height));
    }

    [Fact]
    public void ARowIsAsHighAsBoxesThatWrapInAPartOfItsWidth()
    {
        // Two boxes that ask for 60 each and hold less, in the 100 beside a label.
        LayoutNode Box() => new() { Style = new LayoutStyle { FlexGrow = 1, FlexBasis = 60, MinWidth = 0, Height = 20 }, Children = [new LayoutNode { Measure = Words("a") }] };
        var row = new LayoutNode
        {
            Style = new LayoutStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center },
            Children =
            [
                new LayoutNode { Style = new LayoutStyle { Width = 100, Height = 10, FlexShrink = 0 } },
                new LayoutNode
                {
                    Style = new LayoutStyle { FlexGrow = 1, FlexBasis = 50, MinWidth = 0 },
                    Children = [new LayoutNode { Style = new LayoutStyle { FlexGrow = 1, FlexBasis = 0, MinWidth = 0, FlexWrap = FlexWrap.Wrap }, Children = [Box(), Box()] }],
                },
            ],
        };
        var root = Layout.ComputeLayout(new LayoutNode { Style = new LayoutStyle { Width = 200, FlexDirection = FlexDirection.Column }, Children = [row] }, 200, 500);
        Assert.Equal(40.0, root.Children[0].Height);
    }

    [Fact]
    public void RowLayoutDistributesFlexGrowGapPaddingAndMarginDeterministically()
    {
        var tree = new LayoutNode
        {
            Id = "root",
            Style = new LayoutStyle
            {
                Width = 300,
                Height = 100,
                FlexDirection = FlexDirection.Row,
                Padding = 10,
                Gap = 10,
            },
            Children =
            [
                new LayoutNode { Id = "fixed", Style = new LayoutStyle { Width = 50, Height = 40 } },
                new LayoutNode { Id = "grow1", Style = new LayoutStyle { FlexGrow = 1, Height = 40 } },
                new LayoutNode { Id = "grow2", Style = new LayoutStyle { FlexGrow = 2, Height = 40, Margin = new Edges(0, 5, 0, 5) } },
            ],
        };

        var result = Layout.ComputeLayout(tree, 300, 100);
        var fixedChild = result.Children[0];
        var grow1 = result.Children[1];
        var grow2 = result.Children[2];

        Assert.Equal((10.0, 10.0, 50.0, 40.0), (fixedChild.X, fixedChild.Y, fixedChild.Width, fixedChild.Height));
        Assert.Equal(70.0, grow1.X, 5);
        Assert.Equal(200.0 / 3.0, grow1.Width, 5);
        Assert.Equal(70.0 + 200.0 / 3.0 + 10.0 + 5.0, grow2.X, 5);
        Assert.Equal(400.0 / 3.0, grow2.Width, 5);
    }

    [Fact]
    public void ColumnLayoutShrinksChildrenRespectingBasisAndMinMaxBounds()
    {
        var tree = new LayoutNode
        {
            Id = "root",
            Style = new LayoutStyle { Width = 200, Height = 100, FlexDirection = FlexDirection.Column },
            Children =
            [
                new LayoutNode { Id = "a", Style = new LayoutStyle { FlexBasis = 80, FlexShrink = 1, MinHeight = 50 } },
                new LayoutNode { Id = "b", Style = new LayoutStyle { FlexBasis = 80, FlexShrink = 2, MaxHeight = 60 } },
            ],
        };

        var result = Layout.ComputeLayout(tree, 200, 100);
        Assert.Equal(60.0, result.Children[0].Height, 5);
        Assert.Equal(60.0, result.Children[1].Y, 5);
        Assert.Equal(40.0, result.Children[1].Height, 5);
        Assert.Equal(200.0, result.Children[0].Width);
        Assert.Equal(200.0, result.Children[1].Width);

        var clamped = new LayoutNode
        {
            Id = "root",
            Style = new LayoutStyle { Width = 200, Height = 70, FlexDirection = FlexDirection.Column },
            Children =
            [
                new LayoutNode { Id = "a", Style = new LayoutStyle { FlexBasis = 80, FlexShrink = 1, MinHeight = 55 } },
                new LayoutNode { Id = "b", Style = new LayoutStyle { FlexBasis = 80, FlexShrink = 1, MinHeight = 0 } },
            ],
        };
        var r2 = Layout.ComputeLayout(clamped, 200, 70);
        Assert.Equal(55.0, r2.Children[0].Height, 5);
        Assert.Equal(15.0, r2.Children[1].Height, 5);
    }

    [Fact]
    public void FlexBasisAutoUsesIntrinsicContentUnlikeOmittedFlexBasisWithGrow()
    {
        var autoBasis = new LayoutNode
        {
            Style = new LayoutStyle { Width = 100, Height = 40, FlexDirection = FlexDirection.Row },
            Children =
            [
                new LayoutNode { Style = new LayoutStyle { FlexGrow = 1, FlexBasis = DimensionValue.Auto }, Measure = (_, _) => (40, 10) },
                new LayoutNode { Style = new LayoutStyle { FlexGrow = 1, FlexBasis = DimensionValue.Auto }, Measure = (_, _) => (20, 10) },
            ],
        };
        var outAuto = Layout.ComputeLayout(autoBasis, 100, 40);
        Assert.Equal(60.0, outAuto.Children[0].Width, 5);
        Assert.Equal(40.0, outAuto.Children[1].Width, 5);

        var omittedBasis = new LayoutNode
        {
            Style = new LayoutStyle { Width = 100, Height = 40, FlexDirection = FlexDirection.Row },
            Children =
            [
                new LayoutNode { Style = new LayoutStyle { FlexGrow = 1 }, Measure = (_, _) => (40, 10) },
                new LayoutNode { Style = new LayoutStyle { FlexGrow = 1 }, Measure = (_, _) => (20, 10) },
            ],
        };
        var outOmitted = Layout.ComputeLayout(omittedBasis, 100, 40);
        Assert.Equal(50.0, outOmitted.Children[0].Width, 5);
        Assert.Equal(50.0, outOmitted.Children[1].Width, 5);
    }

    [Theory]
    [InlineData(JustifyContent.Start, 0, 30, 10)]
    [InlineData(JustifyContent.Center, 25, 55, 10)]
    [InlineData(JustifyContent.End, 50, 80, 10)]
    [InlineData(JustifyContent.SpaceBetween, 0, 80, 0)]
    [InlineData(JustifyContent.SpaceAround, 15, 65, 0)]
    [InlineData(JustifyContent.SpaceEvenly, 20, 60, 0)]
    public void PercentageJustifyContentAlignItemsAndAlignSelfWork(
        JustifyContent justify,
        double expectedX0,
        double expectedX1,
        double gap)
    {
        var tree = new LayoutNode
        {
            Style = new LayoutStyle
            {
                Width = 100,
                Height = 50,
                FlexDirection = FlexDirection.Row,
                JustifyContent = justify,
                AlignItems = AlignItems.Center,
                Gap = gap,
            },
            Children =
            [
                new LayoutNode { Style = new LayoutStyle { Width = DimensionValue.Percent(20), Height = 20 } },
                new LayoutNode { Style = new LayoutStyle { Width = 20, Height = 10, AlignSelf = AlignSelf.End } },
            ],
        };
        var result = Layout.ComputeLayout(tree, 100, 50);
        Assert.Equal(expectedX0, result.Children[0].X, 5);
        Assert.Equal(15.0, result.Children[0].Y, 5);
        Assert.Equal(20.0, result.Children[0].Width, 5);
        Assert.Equal(expectedX1, result.Children[1].X, 5);
        Assert.Equal(40.0, result.Children[1].Y, 5);
    }

    [Fact]
    public void AbsolutePositioningSupportsSingleAndDualAnchorStretchingAndExcludesFromFlow()
    {
        var tree = new LayoutNode
        {
            Style = new LayoutStyle { Width = 200, Height = 120, FlexDirection = FlexDirection.Row, Padding = 10 },
            Children =
            [
                new LayoutNode { Id = "flow", Style = new LayoutStyle { Width = 40, Height = 30 } },
                new LayoutNode { Id = "badge", Style = new LayoutStyle { Position = PositionMode.Absolute, Right = 12, Bottom = 8, Width = 24, Height = 16 } },
                new LayoutNode { Id = "inset", Style = new LayoutStyle { Position = PositionMode.Absolute, Top = 10, Right = 20, Bottom = 30, Left = 40 } },
                new LayoutNode { Id = "unanchored", Style = new LayoutStyle { Position = PositionMode.Absolute, Width = 15, Height = 12, Margin = new Edges(2, 0, 0, 3) } },
            ],
        };

        var result = Layout.ComputeLayout(tree, 200, 120);
        Assert.Equal((10.0, 10.0, 40.0, 30.0), (result.Children[0].X, result.Children[0].Y, result.Children[0].Width, result.Children[0].Height));
        Assert.Equal((164.0, 96.0, 24.0, 16.0), (result.Children[1].X, result.Children[1].Y, result.Children[1].Width, result.Children[1].Height));
        Assert.Equal((40.0, 10.0, 140.0, 80.0), (result.Children[2].X, result.Children[2].Y, result.Children[2].Width, result.Children[2].Height));
        Assert.Equal((13.0, 12.0, 15.0, 12.0), (result.Children[3].X, result.Children[3].Y, result.Children[3].Width, result.Children[3].Height));
    }

    [Fact]
    public void ANodeInLineMovesByItsOffsetsAndItsSiblingsStay()
    {
        var result = Layout.ComputeLayout(new LayoutNode
        {
            Style = new LayoutStyle { Width = 220, Height = 120, FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Start, Padding = 10 },
            Children =
            [
                new LayoutNode { Style = new LayoutStyle { Width = 40, Height = 30, Left = 5, Top = -4 } },
                new LayoutNode { Style = new LayoutStyle { Width = 40, Height = 30, Right = 6, Bottom = 7 } },
                // Left and Top win, and a share is one of the content of the parent: 200 x 100.
                new LayoutNode { Style = new LayoutStyle { Width = 40, Height = 30, Left = DimensionValue.Percent(10), Right = 99, Top = DimensionValue.Percent(50), Bottom = 99 } },
                new LayoutNode { Style = new LayoutStyle { Width = 40, Height = 30 } },
            ],
        }, 220, 120);
        Assert.Equal([(15.0, 6.0), (44.0, 3.0), (110.0, 60.0), (130.0, 10.0)], result.Children.Select(static c => (c.X, c.Y)));
        Assert.All(result.Children, static c => Assert.Equal((40.0, 30.0), (c.Width, c.Height)));
    }

    [Fact]
    public void OverflowClipIntersectsNestedClipRectsAndInvisibleChildCollapses()
    {
        var tree = new LayoutNode
        {
            Style = new LayoutStyle { Width = 200, Height = 200, Overflow = OverflowMode.Clip, Padding = 20, FlexDirection = FlexDirection.Column },
            Children =
            [
                new LayoutNode { Visible = false, Style = new LayoutStyle { Width = 90, Height = 90 } },
                new LayoutNode
                {
                    Style = new LayoutStyle { Width = 100, Height = 100, Overflow = OverflowMode.Clip },
                    Children =
                    [
                        new LayoutNode { Style = new LayoutStyle { Position = PositionMode.Absolute, Left = 60, Top = 60, Width = 80, Height = 80 } },
                    ],
                },
            ],
        };

        var result = Layout.ComputeLayout(tree, 200, 200);
        Assert.Equal(new LayoutRect(0, 0, 200, 200), result.ClipRect);
        Assert.Equal((20.0, 20.0, 0.0, 0.0), (result.Children[0].X, result.Children[0].Y, result.Children[0].Width, result.Children[0].Height));
        Assert.Equal(new LayoutRect(20, 20, 100, 100), result.Children[1].ClipRect);
        Assert.Equal(new LayoutRect(20, 20, 100, 100), result.Children[1].Children[0].ClipRect);
        Assert.Equal((80.0, 80.0), (result.Children[1].Children[0].X, result.Children[1].Children[0].Y));
    }

    [Fact]
    public void MeasureReceivesExactAndAtMostInnerWidths()
    {
        var calls = new List<(double? Width, MeasureMode Mode)>();
        LayoutMeasure measure = (w, mode) =>
        {
            calls.Add((w, mode));
            return (10.0, 10.0);
        };
        Layout.ComputeLayout(
            new LayoutNode
            {
                Style = new LayoutStyle { Width = 200, Height = 100, FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Start },
                Children =
                [
                    new LayoutNode { Measure = measure, Style = new LayoutStyle { Padding = 5 } },
                    new LayoutNode { Measure = measure, Style = new LayoutStyle { Width = 50, Height = DimensionValue.Auto, Padding = 5 } },
                ],
            },
            200,
            100);

        Assert.Contains((190.0, MeasureMode.AtMost), calls);
        Assert.Contains((40.0, MeasureMode.Exact), calls);
    }

    [Fact]
    public void IntrinsicDimensionKeywordsSizeNarrowestWidestAndFitContent()
    {
        ComputedLayout Sized(DimensionValue width, double available) =>
            Layout.ComputeLayout(
                new LayoutNode
                {
                    Style = new LayoutStyle { Width = available, Height = 100, FlexDirection = FlexDirection.Column, AlignItems = AlignItems.Start },
                    Children = [new LayoutNode { Style = new LayoutStyle { Width = width }, Measure = Words("aa bbbb c") }],
                },
                200,
                100).Children[0];

        Assert.Equal((40.0, 30.0), (Sized(DimensionValue.MinContent, 200).Width, Sized(DimensionValue.MinContent, 200).Height));
        Assert.Equal((90.0, 10.0), (Sized(DimensionValue.MaxContent, 30).Width, Sized(DimensionValue.MaxContent, 30).Height));
        Assert.Equal((90.0, 10.0), (Sized(DimensionValue.FitContent, 200).Width, Sized(DimensionValue.FitContent, 200).Height));
        Assert.Equal((60.0, 20.0), (Sized(DimensionValue.FitContent, 60).Width, Sized(DimensionValue.FitContent, 60).Height));
        Assert.Equal((40.0, 30.0), (Sized(DimensionValue.FitContent, 20).Width, Sized(DimensionValue.FitContent, 20).Height));

        var row = Layout.ComputeLayout(
            new LayoutNode
            {
                Style = new LayoutStyle { Width = 300, Height = 50, FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Start },
                Children =
                [
                    new LayoutNode
                    {
                        Style = new LayoutStyle { Width = DimensionValue.MinContent, FlexDirection = FlexDirection.Row, Gap = 5, Padding = Edges.Symmetric(0, 2) },
                        Children = [new LayoutNode { Measure = Words("aa bbb") }, new LayoutNode { Measure = Words("cccc d") }],
                    },
                ],
            },
            300,
            50);
        Assert.Equal(30.0 + 5.0 + 40.0 + 4.0, row.Children[0].Width);

        var clampedLabel = Layout.ComputeLayout(
            new LayoutNode
            {
                Style = new LayoutStyle { Width = 50, Height = 50, FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Start },
                Children =
                [
                    new LayoutNode { Style = new LayoutStyle { Width = 40 } },
                    new LayoutNode { Style = new LayoutStyle { MinWidth = DimensionValue.MinContent }, Measure = Words("aa bbbb") },
                    new LayoutNode { Measure = Words("cc") },
                ],
            },
            50,
            50);
        Assert.Equal((40.0, 20.0), (clampedLabel.Children[1].Width, clampedLabel.Children[1].Height));
    }

    [Fact]
    public void FlexWrapAndAlignContentSpreadLinesCorrectly()
    {
        static LayoutNode Chips(double? height = null, AlignContent? alignContent = null, FlexWrap wrap = FlexWrap.Wrap) => new()
        {
            Style = new LayoutStyle
            {
                Width = 100,
                Height = height,
                FlexDirection = FlexDirection.Row,
                FlexWrap = wrap,
                AlignContent = alignContent,
                Gap = new Gap(5, 10),
            },
            Children =
            [
                new LayoutNode { Style = new LayoutStyle { Width = 40, Height = 20 } },
                new LayoutNode { Style = new LayoutStyle { Width = 40, Height = 20 } },
                new LayoutNode { Style = new LayoutStyle { Width = 40, Height = 20 } },
            ],
        };

        var wrapped = Layout.ComputeLayout(
            new LayoutNode { Style = new LayoutStyle { FlexDirection = FlexDirection.Column, AlignItems = AlignItems.Start }, Children = [Chips()] },
            200,
            200).Children[0];
        Assert.Equal([(0.0, 0.0), (50.0, 0.0), (0.0, 25.0)], wrapped.Children.Select(c => (c.X, c.Y)).ToArray());
        Assert.Equal(45.0, wrapped.Height);

        static double[] LineYs(AlignContent align) =>
            Layout.ComputeLayout(Chips(100, align), 100, 100).Children.Select(c => c.Y).ToArray();
        Assert.Equal([0.0, 0.0, 25.0], LineYs(AlignContent.Start));
        Assert.Equal([27.5, 27.5, 52.5], LineYs(AlignContent.Center));
        Assert.Equal([55.0, 55.0, 80.0], LineYs(AlignContent.End));
        Assert.Equal([0.0, 0.0, 80.0], LineYs(AlignContent.SpaceBetween));
        Assert.Equal([0.0, 0.0, 52.5], LineYs(AlignContent.Stretch));

        var nowrap = Layout.ComputeLayout(Chips(100, wrap: FlexWrap.Nowrap), 100, 100);
        Assert.Equal([0.0, 0.0, 0.0], nowrap.Children.Select(c => c.Y).ToArray());
        Assert.Equal(200.0 / 3.0 + 20.0 / 3.0, nowrap.Children[2].X, 5);
    }

    [Fact]
    public void LayoutCacheReusesSubtreeUnderSameConstraintsAndRecomputesWhenChanged()
    {
        var calls = 0;
        var label = new LayoutNode
        {
            Measure = (w, mode) =>
            {
                calls++;
                return Words("aa bbbb c")(w, mode);
            },
        };
        var panel = new LayoutNode { Style = new LayoutStyle { FlexDirection = FlexDirection.Column }, Children = [label] };
        var first = Layout.ComputeLayout(new LayoutNode { Style = new LayoutStyle { FlexDirection = FlexDirection.Row }, Children = [panel] }, 200, 100);
        var measured = calls;
        Assert.True(measured > 0);

        var second = Layout.ComputeLayout(
            new LayoutNode { Style = new LayoutStyle { FlexDirection = FlexDirection.Row }, Children = [panel, new LayoutNode { Style = new LayoutStyle { Width = 0 } }] },
            200,
            100);
        Assert.Equal(measured, calls);
        Assert.Same(first.Children[0], second.Children[0]);

        var narrow = Layout.ComputeLayout(new LayoutNode { Style = new LayoutStyle { FlexDirection = FlexDirection.Row }, Children = [panel] }, 50, 100);
        Assert.True(calls > measured);
        Assert.Equal(30.0, narrow.Children[0].Children[0].Height);
    }

    [Fact]
    public void ScrollContainersPreserveChildSizeAlongScrollAxisAndTrackScrollExtents()
    {
        static ComputedLayout List(OverflowMode? overflow, ScrollAxis? axis, LayoutNode[] children) =>
            Layout.ComputeLayout(
                new LayoutNode
                {
                    Style = new LayoutStyle
                    {
                        Width = 100,
                        Height = 50,
                        Padding = 5,
                        FlexDirection = FlexDirection.Column,
                        Gap = 10,
                        Overflow = overflow,
                        ScrollAxis = axis,
                    },
                    Children = children,
                },
                100,
                50);

        var extents = List(null, null, [
            new LayoutNode { Style = new LayoutStyle { Height = 40 } },
            new LayoutNode { Style = new LayoutStyle { Height = 40, Width = 130 } },
            new LayoutNode { Style = new LayoutStyle { Position = PositionMode.Absolute, Top = 120, Left = 0, Width = 10, Height = 10 } },
        ]);
        Assert.Equal(135.0, extents.ScrollHeight);
        Assert.Equal(140.0, extents.ScrollWidth);

        var small = List(null, null, [new LayoutNode { Style = new LayoutStyle { Height = 10 } }]);
        Assert.Equal((100.0, 50.0), (small.ScrollWidth, small.ScrollHeight));

        var scrollY = List(OverflowMode.Scroll, null, [
            new LayoutNode { Style = new LayoutStyle { Height = 40 } },
            new LayoutNode { Style = new LayoutStyle { Height = 40 } },
        ]);
        Assert.Equal([40.0, 40.0], scrollY.Children.Select(c => c.Height).ToArray());
        Assert.Equal(100.0, scrollY.ScrollHeight);
        Assert.Equal(new LayoutRect(0, 0, 100, 50), scrollY.ClipRect);

        var scrollX = List(OverflowMode.Scroll, ScrollAxis.X, [
            new LayoutNode { Style = new LayoutStyle { Height = 40 } },
            new LayoutNode { Style = new LayoutStyle { Height = 40 } },
        ]);
        Assert.Equal([15.0, 15.0], scrollX.Children.Select(c => c.Height).ToArray());
    }

    [Fact]
    public void InlineMeasurementCacheHitsRecentSizesAndEvictsLeastRecentlyUsed()
    {
        var calls = 0;
        var leaf = new LayoutNode
        {
            Measure = (avail, _) =>
            {
                calls++;
                var w = avail ?? 100.0;
                return (Math.Min(w, 100.0), w < 50.0 ? 40.0 : 20.0);
            },
        };

        static ComputedLayout MeasureAt(LayoutNode child, double width) =>
            Layout.ComputeLayout(
                new LayoutNode
                {
                    Style = new LayoutStyle { FlexDirection = FlexDirection.Row, Width = width, Height = 100 },
                    Children = [child],
                },
                width,
                100);

        // Fill 4 inline LRU slots with distinct widths.
        MeasureAt(leaf, 10);
        MeasureAt(leaf, 20);
        MeasureAt(leaf, 30);
        MeasureAt(leaf, 40);
        Assert.Equal(4, calls);

        // Touching width 10 promotes it to MRU (making width 20 the LRU) with zero new Measure calls.
        MeasureAt(leaf, 10);
        MeasureAt(leaf, 30);
        MeasureAt(leaf, 40);
        Assert.Equal(4, calls);

        // 5th distinct width evicts width 20 (LRU).
        MeasureAt(leaf, 60);
        Assert.Equal(5, calls);

        // Widths 10, 30, 40, 60 remain cached hits.
        MeasureAt(leaf, 10);
        MeasureAt(leaf, 30);
        MeasureAt(leaf, 40);
        MeasureAt(leaf, 60);
        Assert.Equal(5, calls);

        // Width 20 was evicted and must re-measure once.
        MeasureAt(leaf, 20);
        Assert.Equal(6, calls);
    }

    [Fact]
    public void MultiLineWrappedFlexResolvesExactGeometryAndPoolsWorkBuffers()
    {
        var styleA = new LayoutStyle { FlexBasis = 40, FlexGrow = 1, MaxWidth = 44, MinHeight = 8 };
        var styleB = new LayoutStyle { FlexBasis = 40, FlexGrow = 1, Height = 12 };
        var children = new List<LayoutNode>(26);
        for (var r = 0; r < 12; r++)
        {
            if (r == 6)
            {
                children.Add(new LayoutNode { Id = "hidden", Visible = false, Style = styleB });
            }
            children.Add(new LayoutNode { Id = $"a-{r}", Style = styleA });
            children.Add(new LayoutNode { Id = $"b-{r}", Style = styleB });
        }
        children.Add(new LayoutNode
        {
            Id = "abs",
            Style = new LayoutStyle { Position = PositionMode.Absolute, Right = 5, Bottom = 7, Width = 15, Height = 9 },
        });

        var root = new LayoutNode
        {
            Style = new LayoutStyle
            {
                Width = 100,
                Height = 300,
                FlexDirection = FlexDirection.Row,
                FlexWrap = FlexWrap.Wrap,
                AlignContent = AlignContent.Start,
                AlignItems = AlignItems.Stretch,
                Gap = new Gap(Row: 4, Column: 6),
            },
            Children = children,
        };

        var laid = Layout.ComputeLayout(root, 100, 300);
        var idx = 0;
        for (var r = 0; r < 12; r++)
        {
            if (r == 6)
            {
                var hidden = laid.Children[idx++];
                Assert.Equal((0.0, 0.0, 0.0, 0.0), (hidden.X, hidden.Y, hidden.Width, hidden.Height));
            }
            var y = r * 16.0;
            var a = laid.Children[idx++];
            var b = laid.Children[idx++];
            Assert.Equal((0.0, y, 44.0, 12.0), (a.X, a.Y, a.Width, a.Height));
            Assert.Equal((50.0, y, 50.0, 12.0), (b.X, b.Y, b.Width, b.Height));
        }
        var abs = laid.Children[idx];
        Assert.Equal((80.0, 284.0, 15.0, 9.0), (abs.X, abs.Y, abs.Width, abs.Height));

        // Repeated wrapping layout with 200 cached leaves should not allocate per-item FlexItem or per-line List objects.
        var leafStyle = new LayoutStyle { Width = 40, Height = 10 };
        var many = new LayoutNode[200];
        for (var i = 0; i < many.Length; i++)
        {
            many[i] = new LayoutNode { Style = leafStyle };
        }
        var wrapRoot = new LayoutNode
        {
            Style = new LayoutStyle { FlexWrap = FlexWrap.Wrap, AlignContent = AlignContent.Start },
            Children = many,
        };
        _ = Layout.ComputeLayout(wrapRoot, 100, 1000);
        _ = Layout.ComputeLayout(wrapRoot, 100, 1001);

        // A new viewport height each run defeats the layout cache so every run lays out again.
        var height = 1001;
        var alloc = Allocations.Measure(() => Layout.ComputeLayout(wrapRoot, 100, ++height));
        Assert.True(alloc < 6000, $"Expected pooled FlexItem/line slices with minimal allocation, got {alloc} bytes.");
    }
}
