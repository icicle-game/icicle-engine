using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.UI.Tests;

public sealed class CoreHelpersTests
{
    // --- FuzzyMatch ---

    [Fact]
    public void FuzzyMatchScoresWordStartsStringStartCamelCaseExactCaseAndGaps()
    {
        var ss = FuzzyMatch.Match("ss", "Save Scene");
        Assert.NotNull(ss);
        Assert.Equal(19.0, ss.Score);
        Assert.Equal<int>([0, 5], ss.Positions);

        Assert.Null(FuzzyMatch.Match("xyz", "Save Scene"));
        Assert.Null(FuzzyMatch.Match("sx", "Save Scene"));

        var ms = FuzzyMatch.Match("ms", "Mesh Settings");
        Assert.NotNull(ms);
        Assert.Equal(19.0, ms.Score);
        Assert.Equal<int>([0, 5], ms.Positions);

        var ui = FuzzyMatch.Match("ui", "setUiScale");
        Assert.NotNull(ui);
        Assert.Equal(13.0, ui.Score);
        Assert.Equal<int>([3, 4], ui.Positions);

        Assert.Equal(5.0, FuzzyMatch.Match("s", "xxxxxxxx.s")?.Score);
        Assert.Equal(14.0, FuzzyMatch.Match("S", "Save")?.Score);
        Assert.Equal(13.0, FuzzyMatch.Match("s", "Save")?.Score);
    }

    [Fact]
    public void FuzzyMatchCombinesMultipleWordsInAnyOrderAndHandlesBlankQuery()
    {
        var save = FuzzyMatch.Match("save", "File: Save Scene")!;
        var scene = FuzzyMatch.Match("scene", "File: Save Scene")!;
        var both = FuzzyMatch.Match("scene save", "File: Save Scene")!;
        Assert.Equal(save.Score + scene.Score, both.Score);
        Assert.Equal<int>([6, 7, 8, 9, 11, 12, 13, 14, 15], both.Positions);

        Assert.Null(FuzzyMatch.Match("save xyz", "File: Save Scene"));

        var blank = FuzzyMatch.Match("  ", "File: Save Scene")!;
        Assert.Equal(0.0, blank.Score);
        Assert.Empty(blank.Positions);
    }

    // --- NumberExpressionEvaluator ---

    private static double EvalValue(string source, double? current = null, string? unit = null)
    {
        var result = NumberExpressionEvaluator.Evaluate(source, current, unit);
        Assert.True(result.IsSuccess, $"{source}: {result.Error}");
        return result.Value;
    }

    [Fact]
    public void NumberExpressionEvaluatesArithmeticPrecedenceConstantsAndFunctions()
    {
        Assert.Equal([42.0, 0.5, 0.001, 250.0, 7.0], [EvalValue("42"), EvalValue(".5"), EvalValue("1e-3"), EvalValue("2.5E2"), EvalValue("  7 ")]);
        Assert.Equal(7.0, EvalValue("1 + 2 * 3"));
        Assert.Equal(9.0, EvalValue("(1 + 2) * 3"));
        Assert.Equal(-4.0, EvalValue("-2^2"));
        Assert.Equal(512.0, EvalValue("2^3^2"));
        Assert.Equal(0.5, EvalValue("7 % 4 - 10 / 4"));
        Assert.Equal(3.0, EvalValue("--3"));
        Assert.Equal(2.0 * Math.PI, EvalValue("2*pi"), 9);
        Assert.Equal(Math.PI / 2.0, EvalValue("tau / 4"), 9);
        Assert.Equal(11.0, EvalValue("sqrt(16) + abs(-1) + min(3, 1, 2) + max(4, 5)"));
        Assert.Equal([3.0, -2.0, 2.0], [EvalValue("round(2.5)"), EvalValue("floor(-1.5)"), EvalValue("ceil(1.2)")]);
    }

    [Fact]
    public void NumberExpressionSupportsRelativeOperatorsUnitsAndFullWidthChars()
    {
        Assert.Equal(7.0, EvalValue("+= 2", current: 5));
        Assert.Equal(3.0, EvalValue("-=1+1", current: 5));
        Assert.Equal(15.0, EvalValue("*= 3", current: 5));
        Assert.Equal(2.5, EvalValue("/= 2", current: 5));

        Assert.Equal(0.5, EvalValue("50cm", unit: "m"), 9);
        Assert.Equal(1000.02, EvalValue("1 km + 20 mm", unit: "m"), 9);
        Assert.Equal(1.0, EvalValue("1m", unit: "m"), 9);
        Assert.Equal(90.0, EvalValue("90°", unit: "°"), 9);
        Assert.Equal(180.0, EvalValue("pi rad", unit: "°"), 9);
        Assert.Equal(2.0, EvalValue("(1 + 1) deg", unit: "°"), 9);

        Assert.Equal(15.5, EvalValue("１２．５ ＋ ３"));
        Assert.Equal(7.0, EvalValue("4 × 2 − 1"));
    }

    [Fact]
    public void NumberExpressionReportsPreciseErrorsAndPositions()
    {
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.Unexpected, 4, ")"), NumberExpressionEvaluator.Evaluate("1 + )").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.UnexpectedEnd, 3), NumberExpressionEvaluator.Evaluate("2 *").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.UnexpectedEnd, 0), NumberExpressionEvaluator.Evaluate("").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.UnknownName, 0, "foo"), NumberExpressionEvaluator.Evaluate("foo + 1").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.UnknownUnit, 2, "kg"), NumberExpressionEvaluator.Evaluate("3 kg", unit: "m").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.UnknownUnit, 2, "cm"), NumberExpressionEvaluator.Evaluate("3 cm", unit: "°").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.UnknownUnit, 2, "cm"), NumberExpressionEvaluator.Evaluate("3 cm").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.NotFinite, 0), NumberExpressionEvaluator.Evaluate("1 / 0").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.UnexpectedEnd, 2), NumberExpressionEvaluator.Evaluate("(1").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.Unexpected, 2, "2"), NumberExpressionEvaluator.Evaluate("1 2").Error);
        Assert.Equal(new NumberExpressionError(NumberExpressionErrorKind.NoCurrent, 0), NumberExpressionEvaluator.Evaluate("+= 1").Error);
    }

    // --- UiAnimationStore ---

    private static List<double> SampleAnimation(
        int fps,
        double seconds,
        double sampleEvery,
        Func<UiAnimationStore, double> step,
        Action<UiAnimationStore> start)
    {
        var store = new UiAnimationStore(new UiStateStore());
        store.BeginFrame(0);
        start(store);
        var outValues = new List<double>();
        var frames = (int)Math.Round(seconds * fps);
        var every = (int)Math.Round(sampleEvery * fps);
        for (var i = 1; i <= frames; i++)
        {
            store.BeginFrame((double)i / fps);
            var v = step(store);
            if (i % every == 0)
            {
                outValues.Add(v);
            }
        }
        return outValues;
    }

    [Fact]
    public void AnimationDampingAndCriticallyDampedSpringAreFrameRateIndependent()
    {
        const double lambda = 6.0;
        var slow = SampleAnimation(30, 0.5, 1.0 / 6.0, s => s.Damp("a", "x", 1, lambda), s => s.Damp("a", "x", 0, lambda));
        var fast = SampleAnimation(144, 0.5, 1.0 / 6.0, s => s.Damp("a", "x", 1, lambda), s => s.Damp("a", "x", 0, lambda));
        Assert.Equal(3, slow.Count);
        for (var i = 0; i < slow.Count; i++)
        {
            var t = (i + 1) / 6.0;
            Assert.Equal(1.0 - Math.Exp(-lambda * (t - 1.0 / 30.0)), slow[i], 6);
            Assert.Equal(1.0 - Math.Exp(-lambda * (t - 1.0 / 144.0)), fast[i], 6);
        }

        var layout = ScaleTokens.Motion(false).Layout;
        var omega = 2.0 * Math.PI / (layout.DurationMs / 1000.0);
        foreach (var fps in new[] { 30, 144 })
        {
            var values = SampleAnimation(fps, 1.0 / 3.0, 1.0 / 6.0, s => s.Spring("a", "x", 100, layout), s => s.Spring("a", "x", 0, layout));
            Assert.Equal(2, values.Count);
            for (var i = 0; i < values.Count; i++)
            {
                var t = (i + 1) / 6.0 - 1.0 / fps;
                Assert.Equal(100.0 - 100.0 * (1.0 + omega * t) * Math.Exp(-omega * t), values[i], 6);
            }
        }
    }

    [Fact]
    public void AnimationDampColorInterpolatesInOklabAndFadesAlphaInOut()
    {
        var halfLambda = Math.Log(2.0) * 60.0;
        var s = new UiAnimationStore(new UiStateStore());
        s.BeginFrame(0);
        s.DampColor("a", "bg", UiColor.Black, halfLambda);
        s.BeginFrame(1.0 / 60.0);
        s.DampColor("a", "bg", UiColor.White, halfLambda);
        s.BeginFrame(2.0 / 60.0);
        var mid = s.DampColor("a", "bg", UiColor.White, halfLambda)!.Value;
        Assert.Equal(0.3886, mid.R, 3);
        Assert.Equal(0.3886, mid.G, 3);
        Assert.Equal(0.3886, mid.B, 3);
        Assert.Equal(1.0, mid.A);

        var fade = new UiAnimationStore(new UiStateStore());
        fade.BeginFrame(0);
        Assert.Null(fade.DampColor("a", "bg", null, halfLambda));
        fade.BeginFrame(1.0 / 60.0);
        Assert.Equal(new UiColor(1, 1, 1, 0), fade.DampColor("a", "bg", UiColor.White, halfLambda));
        fade.BeginFrame(2.0 / 60.0);
        var shown = fade.DampColor("a", "bg", UiColor.White, halfLambda)!.Value;
        Assert.Equal(1.0, shown.R, 6);
        Assert.Equal(0.5, shown.A, 6);

        UiColor? gone = shown;
        for (var i = 3; i < 60 && gone is not null; i++)
        {
            fade.BeginFrame(i / 60.0);
            gone = fade.DampColor("a", "bg", null, halfLambda);
        }
        Assert.Null(gone);
        Assert.False(fade.Active);
    }

    [Fact]
    public void AnimationPresenceSpringRetargetBounceReduceMotionAndSnapAllWork()
    {
        var exited = new List<string>();
        var s = new UiAnimationStore(new UiStateStore(), exited.Add);
        var motion = ScaleTokens.Motion(false);
        double now = 0;

        UiPresence Run(double ms, bool open)
        {
            var last = s.Presence("p", open);
            for (var i = 0; i < (int)Math.Round(ms / 10.0); i++)
            {
                now += 0.01;
                s.BeginFrame(now);
                last = s.Presence("p", open);
            }
            return last;
        }

        s.BeginFrame(now);
        Assert.Equal(new UiPresence(false, 0), s.Presence("never", false));
        Assert.Equal(new UiPresence(true, 0), s.Presence("p", true));
        Assert.True(Run(motion.Enter.DurationMs / 2.0, true).Value > 0.75);
        Assert.Equal(1.0, Run(motion.Enter.DurationMs / 2.0, true).Value);
        Run(10, true);
        Assert.False(s.Active);

        now += 1.0;
        s.BeginFrame(now);
        Assert.Equal(new UiPresence(true, 1), s.Presence("p", false));
        Assert.True(s.Leaving("p"));
        Assert.True(Run(motion.Exit.DurationMs / 2.0, false).Value > 0.6);
        Assert.Equal(new UiPresence(true, 0), Run(motion.Exit.DurationMs / 2.0, false));
        Assert.Equal(["p"], exited);
        Assert.Equal(new UiPresence(false, 0), Run(10, false));

        // Bouncy spring overshoots and settles.
        var bouncy = new UiAnimationStore(new UiStateStore());
        bouncy.BeginFrame(0);
        bouncy.Spring("a", "x", 0, motion.Layout);
        var peak = 0.0;
        var frames = 0;
        for (var i = 1; bouncy.Active || i == 1; i++)
        {
            bouncy.BeginFrame(i / 60.0);
            peak = Math.Max(peak, bouncy.Spring("a", "x", 100, new UiSpring(250, 0.5)));
            frames = i;
        }
        Assert.True(peak > 110.0);
        Assert.True(frames < 240);

        // Retarget preserves velocity.
        var retarget = new UiAnimationStore(new UiStateStore());
        retarget.BeginFrame(0);
        retarget.Spring("a", "x", 0, motion.Layout);
        var x = 0.0;
        for (var i = 1; i <= 6; i++)
        {
            retarget.BeginFrame(i / 60.0);
            x = retarget.Spring("a", "x", 100, motion.Layout);
        }
        retarget.BeginFrame(7 / 60.0);
        Assert.True(retarget.Spring("a", "x", x, motion.Layout) > x + 1.0);

        // SnapAll and ReduceMotion land immediately.
        retarget.SnapAll();
        retarget.BeginFrame(8 / 60.0);
        Assert.Equal(x, retarget.Spring("a", "x", x, motion.Layout));
        Assert.False(retarget.Active);

        var reduced = new UiAnimationStore(new UiStateStore()) { Tokens = ScaleTokens.Motion(true) };
        reduced.BeginFrame(0);
        reduced.Damp("a", "x", 0, reduced.Tokens.Hover.Lambda);
        reduced.BeginFrame(1 / 60.0);
        Assert.Equal(1.0, reduced.Damp("a", "x", 1, reduced.Tokens.Hover.Lambda));
        Assert.Equal(1.0, reduced.Presence("p", true).Value);
        Assert.False(reduced.Active);
    }

    // --- UiScroll ---

    [Fact]
    public void UiScrollComputesClosedFormDampingRangeClampThumbAndHitTest()
    {
        Assert.Equal((0.0, 0.0), UiScroll.ScrollAt(null, 100));
        var state = new UiScrollState(0, 0, 0, 60, T0: 1000, T95: 120);
        Assert.Equal((0.0, 0.0), UiScroll.ScrollAt(state, 1000));
        Assert.Equal(57.0, UiScroll.ScrollAt(state, 1120).Y, 0);
        Assert.Equal((0.0, 60.0), UiScroll.ScrollAt(state, 2000));
        Assert.Equal((0.0, 60.0), UiScroll.ScrollAt(state with { T95 = 0 }, 1000));

        var box = Layout.ComputeLayout(
            new LayoutNode
            {
                Style = new LayoutStyle { Width = 100, Height = 50, FlexDirection = FlexDirection.Column, Overflow = OverflowMode.Scroll },
                Children = Enumerable.Range(0, 10).Select(_ => new LayoutNode { Style = new LayoutStyle { Height = 20 } }).ToArray(),
            },
            100,
            50);

        Assert.Equal((0.0, 150.0), UiScroll.ScrollRange(box));
        Assert.Equal((0.0, 150.0), UiScroll.ClampScroll(box, 20, 999));
        Assert.Equal((0.0, 0.0), UiScroll.ClampScroll(box, -5, -10));

        var thumb = UiScroll.ScrollThumb(box, axis: 1, pos: 75, width: ScrollbarMetrics.Thumb);
        Assert.NotNull(thumb);
        Assert.Equal(new LayoutRect(94, 15, 4, 20), thumb.Value.Rect);
        Assert.Equal(26.0, thumb.Value.Travel);
        Assert.Null(UiScroll.ScrollThumb(box, axis: 0, pos: 0, width: ScrollbarMetrics.Thumb));

        var hoverThumb = UiScroll.ScrollThumb(box, axis: 1, pos: 0, width: ScrollbarMetrics.HoverThumb);
        Assert.Equal(new LayoutRect(93, 2, 6, 20), hoverThumb!.Value.Rect);

        Assert.True(UiScroll.OnScrollbar(box, axis: 1, x: 96, y: 20));
        Assert.False(UiScroll.OnScrollbar(box, axis: 1, x: 50, y: 20));
        Assert.False(UiScroll.OnScrollbar(box, axis: 0, x: 50, y: 48));

        // Dual-axis scroll leaves an 8 px corner free on both tracks.
        var both = Layout.ComputeLayout(
            new LayoutNode
            {
                Style = new LayoutStyle { Width = 100, Height = 100, Overflow = OverflowMode.Scroll, ScrollAxis = ScrollAxis.Both },
                Children = [new LayoutNode { Style = new LayoutStyle { Width = 200, Height = 200 } }],
            },
            100,
            100);
        Assert.Equal((100.0, 100.0), UiScroll.ScrollRange(both));
        var bothY = UiScroll.ScrollThumb(both, axis: 1, pos: 0, width: 4)!.Value;
        // Track = 100 - 4 - 8 = 88; thumb = 88 * 100 / 200 = 44; travel = 44.
        Assert.Equal(44.0, bothY.Rect.Height, 6);
        Assert.Equal(44.0, bothY.Travel, 6);
    }

    // --- UiQuadRaycaster ---

    [Fact]
    public void UiQuadRaycasterHitsTranslatedAndRotatedQuadsAndRejectsMissesAndBackFaces()
    {
        double[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
        var hit = UiQuadRaycaster.Raycast((0.5, 0.25, 3), (0, 0, -1), identity, 2, 1, 400, 200);
        Assert.NotNull(hit);
        Assert.Equal(3.0, hit.Value.Distance, 6);
        Assert.Equal(0.75, hit.Value.Uv.U, 6);
        Assert.Equal(0.25, hit.Value.Uv.V, 6);
        Assert.Equal(300.0, hit.Value.Pixel.X, 5);
        Assert.Equal(50.0, hit.Value.Pixel.Y, 5);
        Assert.Equal((0.5, 0.25, 0.0), hit.Value.WorldPoint);

        Assert.Null(UiQuadRaycaster.Raycast((1.2, 0, 3), (0, 0, -1), identity, 2, 1, 400, 200));
        Assert.Null(UiQuadRaycaster.Raycast((0, 0, 3), (1, 0, 0), identity, 2, 1, 400, 200));
        Assert.Null(UiQuadRaycaster.Raycast((0, 0, -3), (0, 0, -1), identity, 2, 1, 400, 200));
        Assert.Null(UiQuadRaycaster.Raycast((0, 0, -3), (0, 0, 1), identity, 2, 1, 400, 200));
        Assert.NotNull(UiQuadRaycaster.Raycast((0, 0, -3), (0, 0, 1), identity, 2, 1, 400, 200, doubleSided: true));

        double[] singular = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0];
        Assert.Null(UiQuadRaycaster.InvertLinear(singular));
        Assert.Null(UiQuadRaycaster.Raycast((0, 0, 3), (0, 0, -1), singular, 2, 1));

        double[] rotY90 = [0, 0, 1, 5, 0, 1, 0, 2, -1, 0, 0, 0];
        var hitRot = UiQuadRaycaster.Raycast((8, 2, 0), (-1, 0, 0), rotY90, 2, 1, 400, 200);
        Assert.NotNull(hitRot);
        Assert.Equal(3.0, hitRot.Value.Distance, 5);
        Assert.Equal(0.5, hitRot.Value.Uv.U, 5);
        Assert.Equal(0.5, hitRot.Value.Uv.V, 5);
    }

    // --- TextEditHelpers & TextUndoStack ---

    [Fact]
    public void TextEditHelpersHandleGraphemeClustersWordsAndEdits()
    {
        const string family = "👨‍👩‍👧";
        var text = $"a{family}🇨🇳e\u0301b";
        Assert.Equal(1 + family.Length, TextEditHelpers.NextGrapheme(text, 1));
        Assert.Equal(1 + family.Length + 4, TextEditHelpers.NextGrapheme(text, 1 + family.Length));
        Assert.Equal(text.Length - 3, TextEditHelpers.PrevGrapheme(text, text.Length - 1));
        Assert.Equal(text.Length, TextEditHelpers.NextGrapheme(text, text.Length));
        Assert.Equal(0, TextEditHelpers.PrevGrapheme(text, 0));

        Assert.Equal(new UiTextEdit("a", 1, 1), TextEditHelpers.DeleteBackward(new UiTextEdit("ae\u0301", 3, 3), byWord: false));
        Assert.Equal(new UiTextEdit("ho", 1, 1), TextEditHelpers.DeleteBackward(new UiTextEdit("hello", 1, 4), byWord: false));
        Assert.Equal(new UiTextEdit("x", 0, 0), TextEditHelpers.DeleteForward(new UiTextEdit("👍x", 0, 0), byWord: false));

        const string words = "foo bar, baz";
        Assert.Equal(3, TextEditHelpers.NextWord(words, 0));
        Assert.Equal(7, TextEditHelpers.NextWord(words, 3));
        Assert.Equal(12, TextEditHelpers.NextWord(words, 7));
        Assert.Equal(9, TextEditHelpers.PrevWord(words, 12));
        Assert.Equal(4, TextEditHelpers.PrevWord(words, 9));
        Assert.Equal(0, TextEditHelpers.PrevWord(words, 2));

        Assert.Equal(new UiTextEdit("foo ", 4, 4), TextEditHelpers.DeleteBackward(new UiTextEdit("foo bar", 7, 7), byWord: true));
        Assert.Equal(new UiTextEdit(" bar", 0, 0), TextEditHelpers.DeleteForward(new UiTextEdit("foo bar", 0, 0), byWord: true));

        Assert.Equal((4, 7), TextEditHelpers.WordAt("foo bar baz", 5));
        Assert.Equal((4, 7), TextEditHelpers.WordAt("foo bar baz", 7));
        Assert.Equal((0, 2), TextEditHelpers.WordAt("中文 text", 1));
        Assert.Equal((0, 0), TextEditHelpers.WordAt("", 0));

        Assert.Equal(new UiTextEdit("hEYo", 3, 3), TextEditHelpers.ReplaceSelection(new UiTextEdit("hello", 1, 4), "EY"));
        Assert.Equal(new UiTextEdit("x", 1, 1), TextEditHelpers.ReplaceSelection(new UiTextEdit("ab", 2, 0), "x"));
    }

    [Fact]
    public void TextUndoStackJoinsTypingWithin1000MsAndSupportsUndoRedo()
    {
        var stack = new TextUndoStack();
        var edit = new UiTextEdit("", 0, 0);
        foreach (var (ch, t) in new[] { ("a", 0.0), ("b", 400.0), ("c", 900.0) })
        {
            stack.Record(edit, TextEditKind.Type, t);
            edit = TextEditHelpers.ReplaceSelection(edit, ch);
        }
        stack.Record(edit, TextEditKind.Type, 2500.0);
        edit = TextEditHelpers.ReplaceSelection(edit, "d");
        stack.Record(edit, TextEditKind.Delete, 2600.0);
        edit = TextEditHelpers.DeleteBackward(edit, byWord: false);

        edit = stack.Undo(edit)!.Value;
        Assert.Equal(new UiTextEdit("abcd", 4, 4), edit);
        edit = stack.Undo(edit)!.Value;
        Assert.Equal(new UiTextEdit("abc", 3, 3), edit);
        edit = stack.Undo(edit)!.Value;
        Assert.Equal(new UiTextEdit("", 0, 0), edit);
        Assert.Null(stack.Undo(edit));

        edit = stack.Redo(edit)!.Value;
        Assert.Equal(new UiTextEdit("abc", 3, 3), edit);
        stack.Record(edit, TextEditKind.Type, 9000.0);
        Assert.Null(stack.Redo(edit));
    }

    [Fact]
    public void UiStateStoreSweepsEntriesAbsentForTwoFrames()
    {
        var store = new UiStateStore();
        store.Set("n1", "k", 42);
        store.Sweep(new HashSet<string>());
        Assert.Equal(42, store.Get<int>("n1", "k"));
        store.Sweep(new HashSet<string>());
        Assert.False(store.TryGet<int>("n1", "k", out _));
    }
}
