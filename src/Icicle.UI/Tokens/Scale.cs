using System.Collections.Immutable;

namespace Icicle.UI.Tokens;

/// <summary>Control height and padding preference, independent of theme.</summary>
public enum Density
{
    Default,
    Compact,
}

/// <summary>Spacing scale in logical pixels.</summary>
public readonly record struct SpaceTokens(
    double S0,
    double S1,
    double S2,
    double S3,
    double S4,
    double S5,
    double S6,
    double S8,
    double S10,
    double S12)
{
    public double this[int step] => step switch
    {
        0 => S0,
        1 => S1,
        2 => S2,
        3 => S3,
        4 => S4,
        5 => S5,
        6 => S6,
        8 => S8,
        10 => S10,
        12 => S12,
        _ => throw new ArgumentOutOfRangeException(nameof(step), step, "Valid spacing steps are 0, 1, 2, 3, 4, 5, 6, 8, 10, 12."),
    };
}

public readonly record struct SizePadTokens(double Panel, double ControlX);

public readonly record struct SizeGapTokens(double Inline);

public readonly record struct SizeIslandTokens(double Gap, double Radius);

/// <summary>Size ladder in logical pixels before UI scale is applied.</summary>
public sealed record SizeTokens(
    double Row,
    double FieldRow,
    double Control,
    double ControlSm,
    double Tab,
    double Toolbar,
    double Header,
    double StatusBar,
    int IconXs,
    int IconSm,
    int Icon,
    int IconToolbar,
    int IconXl,
    double Checkbox,
    double Scrollbar,
    double SplitterHit,
    double Indent,
    SizePadTokens Pad,
    SizeGapTokens Gap,
    SizeIslandTokens Island);

public readonly record struct TypeToken(
    UiFontFamily FontFamily,
    double FontSize,
    double LineHeight,
    UiFontWeight FontWeight);

public sealed record TypeTokens(
    TypeToken Caption,
    TypeToken Body,
    TypeToken BodyStrong,
    TypeToken Heading,
    TypeToken Title,
    TypeToken Mono);

public readonly record struct RadiusTokens(double Xs, double Sm, double Md, double Lg, double Full);

public readonly record struct StrokeTokens(
    double Hairline,
    double Focus,
    double Indicator,
    double PlayEdge,
    double ViewportSelection);

public readonly record struct BlurTokens(double ViewportChrome);

/// <summary>One shadow layer tinted by <c>shadow.color</c>.</summary>
public readonly record struct ShadowLayer(double X, double Y, double Blur, double Spread, double Alpha);

public sealed record ElevationTokens(
    ImmutableArray<ShadowLayer> None,
    ImmutableArray<ShadowLayer> Low,
    ImmutableArray<ShadowLayer> Mid,
    ImmutableArray<ShadowLayer> High);

public readonly record struct CubicBezier(double X1, double Y1, double X2, double Y2);

/// <summary>Exponential damping covering 95% of distance in <c>T95Ms</c>; <c>Lambda = 3000 / T95Ms</c> per second.</summary>
public readonly record struct DampedMotion(double T95Ms, double Lambda);

public readonly record struct TimedMotion(double DurationMs, CubicBezier Ease);

/// <summary>Spring defined by perceived duration in ms and bounce in <c>[0, 1)</c>; 0 is critically damped.</summary>
public readonly record struct UiSpring(double DurationMs, double Bounce);

public readonly record struct MotionEaseTokens(CubicBezier Out, CubicBezier In);

public sealed record MotionDelayTokens(
    double Tooltip,
    double TooltipWarm,
    double TooltipWarmWindow,
    double Submenu,
    double SubmenuGrace,
    double MenuDragSelect,
    double DragSwitch,
    double DragExpand,
    double AltTap,
    double KeyBurst,
    double StatusReceipt,
    double ToastInfo,
    double ToastWarning,
    double CaretBlink,
    double CaretIdle);

public readonly record struct MotionDragTokens(double Threshold, double ScrubThreshold, double AutoScrollEdge);

public sealed record MotionTokens(
    DampedMotion Hover,
    DampedMotion Press,
    TimedMotion Enter,
    TimedMotion Exit,
    UiSpring Layout,
    MotionEaseTokens Ease,
    MotionDelayTokens Delay,
    MotionDragTokens Drag);

/// <summary>Static and parameterized non-color design token scales.</summary>
public static class ScaleTokens
{
    public static readonly SpaceTokens Space = new(0, 4, 8, 12, 16, 20, 24, 32, 40, 48);

    public static readonly TypeTokens Type = new(
        Caption: MakeType(11, 16, 400),
        Body: MakeType(12, 16, 400),
        BodyStrong: MakeType(12, 16, 500),
        Heading: MakeType(13, 20, 600),
        Title: MakeType(15, 20, 600),
        Mono: MakeType(12, 16, 400, UiFontFamily.Mono));

    public static readonly RadiusTokens Radius = new(Xs: 2, Sm: 4, Md: 6, Lg: 8, Full: 9999);

    public static readonly StrokeTokens Stroke = new(
        Hairline: 1,
        Focus: 2,
        Indicator: 2,
        PlayEdge: 1,
        ViewportSelection: 2);

    public static readonly BlurTokens Blur = new(ViewportChrome: 12);

    private static readonly MotionDelayTokens DefaultDelays = new(
        Tooltip: 500,
        TooltipWarm: 150,
        TooltipWarmWindow: 1000,
        Submenu: 200,
        SubmenuGrace: 300,
        MenuDragSelect: 300,
        DragSwitch: 500,
        DragExpand: 600,
        AltTap: 500,
        KeyBurst: 500,
        StatusReceipt: 4000,
        ToastInfo: 4000,
        ToastWarning: 8000,
        CaretBlink: 530,
        CaretIdle: 5000);

    private static readonly MotionDragTokens DefaultDrag = new(
        Threshold: 4,
        ScrubThreshold: 3,
        AutoScrollEdge: 24);

    public static SizeTokens Size(Density density)
    {
        var d = density == Density.Default;
        return new SizeTokens(
            Row: d ? 24 : 20,
            FieldRow: d ? 28 : 24,
            Control: d ? 24 : 20,
            ControlSm: d ? 20 : 16,
            Tab: d ? 32 : 28,
            Toolbar: d ? 32 : 28,
            Header: d ? 48 : 40,
            StatusBar: d ? 24 : 20,
            IconXs: 12,
            IconSm: 14,
            Icon: 16,
            IconToolbar: d ? 20 : 16,
            IconXl: 32,
            Checkbox: 14,
            Scrollbar: 8,
            SplitterHit: 8,
            Indent: 12,
            Pad: new SizePadTokens(Panel: d ? 12 : 8, ControlX: 8),
            Gap: new SizeGapTokens(Inline: d ? 8 : 4),
            Island: new SizeIslandTokens(Gap: 4, Radius: 6));
    }

    public static ElevationTokens Elevation(ThemeMode mode)
    {
        var k = mode == ThemeMode.Dark ? 1.0 : 0.6;
        ShadowLayer Layer(double y, double blurPx, double alpha) =>
            new(0, y, blurPx, 0, Math.Floor(alpha * k * 1000.0 + 0.5) / 1000.0);

        return new ElevationTokens(
            None: [],
            Low: [Layer(1, 2, 0.24), Layer(2, 6, 0.16)],
            Mid: [Layer(1, 2, 0.2), Layer(4, 12, 0.2)],
            High: [Layer(2, 4, 0.2), Layer(12, 32, 0.28)]);
    }

    public static MotionTokens Motion(bool reduceMotion)
    {
        double Ms(double v) => reduceMotion ? 0.0 : v;
        DampedMotion Damped(double t95) => new(Ms(t95), reduceMotion ? double.PositiveInfinity : 3000.0 / t95);
        var ease = new MotionEaseTokens(
            Out: new CubicBezier(0.2, 0.0, 0.0, 1.0),
            In: new CubicBezier(0.4, 0.0, 1.0, 1.0));
        return new MotionTokens(
            Hover: Damped(120),
            Press: Damped(60),
            Enter: new TimedMotion(Ms(160), ease.Out),
            Exit: new TimedMotion(Ms(100), ease.In),
            Layout: new UiSpring(Ms(250), 0.0),
            Ease: ease,
            Delay: DefaultDelays,
            Drag: DefaultDrag);
    }

    private static TypeToken MakeType(
        double fontSize,
        double lineHeight,
        int weight,
        UiFontFamily fontFamily = UiFontFamily.Sans) =>
        new(
            fontFamily,
            fontSize,
            lineHeight,
            weight == 400 ? UiFontWeight.Normal : weight == 500 ? UiFontWeight.Semibold : UiFontWeight.Bold);
}
