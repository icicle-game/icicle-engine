using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Icicle.UI.Tokens;

/// <summary>All 55 semantic color tokens addressed by dot-path in themes and tooling.</summary>
public enum ColorTokenName
{
    SurfaceApp,
    SurfaceInput,
    SurfacePanel,
    SurfaceRaised,
    SurfaceOverlay,
    SurfaceControl,

    TextPrimary,
    TextSecondary,
    TextTertiary,
    TextDisabled,
    TextOnAccent,

    StateHover,
    StatePress,

    BorderSubtle,
    BorderDefault,
    BorderStrong,

    AccentBase,
    AccentText,
    AccentSolid,
    AccentMuted,

    FocusRing,

    SelectionFocused,
    SelectionUnfocused,

    PlayRunning,
    PlayPaused,

    StatusSuccess,
    StatusWarning,
    StatusDanger,
    StatusInfo,
    StatusSuccessMuted,
    StatusWarningMuted,
    StatusDangerMuted,
    StatusInfoMuted,

    ViewportSelection,
    ViewportActive,
    ViewportHover,
    ViewportChrome,

    GizmoX,
    GizmoY,
    GizmoZ,
    GizmoHover,

    AxisX,
    AxisY,
    AxisZ,

    AssetTypeScene,
    AssetTypeMesh,
    AssetTypeMaterial,
    AssetTypeTexture,
    AssetTypeAnimation,
    AssetTypeAudio,
    AssetTypeVfx,
    AssetTypeScript,
    AssetTypeOther,

    ShadowColor,

    Scrim,
}

/// <summary>Dot-path mapping for all 55 <see cref="ColorTokenName"/> values.</summary>
public static class ColorTokenNames
{
    public static readonly ImmutableArray<ColorTokenName> All =
    [
        ColorTokenName.SurfaceApp,
        ColorTokenName.SurfaceInput,
        ColorTokenName.SurfacePanel,
        ColorTokenName.SurfaceRaised,
        ColorTokenName.SurfaceOverlay,
        ColorTokenName.SurfaceControl,
        ColorTokenName.TextPrimary,
        ColorTokenName.TextSecondary,
        ColorTokenName.TextTertiary,
        ColorTokenName.TextDisabled,
        ColorTokenName.TextOnAccent,
        ColorTokenName.StateHover,
        ColorTokenName.StatePress,
        ColorTokenName.BorderSubtle,
        ColorTokenName.BorderDefault,
        ColorTokenName.BorderStrong,
        ColorTokenName.AccentBase,
        ColorTokenName.AccentText,
        ColorTokenName.AccentSolid,
        ColorTokenName.AccentMuted,
        ColorTokenName.FocusRing,
        ColorTokenName.SelectionFocused,
        ColorTokenName.SelectionUnfocused,
        ColorTokenName.PlayRunning,
        ColorTokenName.PlayPaused,
        ColorTokenName.StatusSuccess,
        ColorTokenName.StatusWarning,
        ColorTokenName.StatusDanger,
        ColorTokenName.StatusInfo,
        ColorTokenName.StatusSuccessMuted,
        ColorTokenName.StatusWarningMuted,
        ColorTokenName.StatusDangerMuted,
        ColorTokenName.StatusInfoMuted,
        ColorTokenName.ViewportSelection,
        ColorTokenName.ViewportActive,
        ColorTokenName.ViewportHover,
        ColorTokenName.ViewportChrome,
        ColorTokenName.GizmoX,
        ColorTokenName.GizmoY,
        ColorTokenName.GizmoZ,
        ColorTokenName.GizmoHover,
        ColorTokenName.AxisX,
        ColorTokenName.AxisY,
        ColorTokenName.AxisZ,
        ColorTokenName.AssetTypeScene,
        ColorTokenName.AssetTypeMesh,
        ColorTokenName.AssetTypeMaterial,
        ColorTokenName.AssetTypeTexture,
        ColorTokenName.AssetTypeAnimation,
        ColorTokenName.AssetTypeAudio,
        ColorTokenName.AssetTypeVfx,
        ColorTokenName.AssetTypeScript,
        ColorTokenName.AssetTypeOther,
        ColorTokenName.ShadowColor,
        ColorTokenName.Scrim,
    ];

    private static readonly FrozenDictionary<string, ColorTokenName> ByDotPath =
        All.ToFrozenDictionary(ToDotPath, static t => t, StringComparer.Ordinal);

    public static string ToDotPath(this ColorTokenName name) => name switch
    {
        ColorTokenName.SurfaceApp => "surface.app",
        ColorTokenName.SurfaceInput => "surface.input",
        ColorTokenName.SurfacePanel => "surface.panel",
        ColorTokenName.SurfaceRaised => "surface.raised",
        ColorTokenName.SurfaceOverlay => "surface.overlay",
        ColorTokenName.SurfaceControl => "surface.control",
        ColorTokenName.TextPrimary => "text.primary",
        ColorTokenName.TextSecondary => "text.secondary",
        ColorTokenName.TextTertiary => "text.tertiary",
        ColorTokenName.TextDisabled => "text.disabled",
        ColorTokenName.TextOnAccent => "text.onAccent",
        ColorTokenName.StateHover => "state.hover",
        ColorTokenName.StatePress => "state.press",
        ColorTokenName.BorderSubtle => "border.subtle",
        ColorTokenName.BorderDefault => "border.default",
        ColorTokenName.BorderStrong => "border.strong",
        ColorTokenName.AccentBase => "accent.base",
        ColorTokenName.AccentText => "accent.text",
        ColorTokenName.AccentSolid => "accent.solid",
        ColorTokenName.AccentMuted => "accent.muted",
        ColorTokenName.FocusRing => "focus.ring",
        ColorTokenName.SelectionFocused => "selection.focused",
        ColorTokenName.SelectionUnfocused => "selection.unfocused",
        ColorTokenName.PlayRunning => "play.running",
        ColorTokenName.PlayPaused => "play.paused",
        ColorTokenName.StatusSuccess => "status.success",
        ColorTokenName.StatusWarning => "status.warning",
        ColorTokenName.StatusDanger => "status.danger",
        ColorTokenName.StatusInfo => "status.info",
        ColorTokenName.StatusSuccessMuted => "status.successMuted",
        ColorTokenName.StatusWarningMuted => "status.warningMuted",
        ColorTokenName.StatusDangerMuted => "status.dangerMuted",
        ColorTokenName.StatusInfoMuted => "status.infoMuted",
        ColorTokenName.ViewportSelection => "viewport.selection",
        ColorTokenName.ViewportActive => "viewport.active",
        ColorTokenName.ViewportHover => "viewport.hover",
        ColorTokenName.ViewportChrome => "viewport.chrome",
        ColorTokenName.GizmoX => "gizmo.x",
        ColorTokenName.GizmoY => "gizmo.y",
        ColorTokenName.GizmoZ => "gizmo.z",
        ColorTokenName.GizmoHover => "gizmo.hover",
        ColorTokenName.AxisX => "axis.x",
        ColorTokenName.AxisY => "axis.y",
        ColorTokenName.AxisZ => "axis.z",
        ColorTokenName.AssetTypeScene => "assetType.scene",
        ColorTokenName.AssetTypeMesh => "assetType.mesh",
        ColorTokenName.AssetTypeMaterial => "assetType.material",
        ColorTokenName.AssetTypeTexture => "assetType.texture",
        ColorTokenName.AssetTypeAnimation => "assetType.animation",
        ColorTokenName.AssetTypeAudio => "assetType.audio",
        ColorTokenName.AssetTypeVfx => "assetType.vfx",
        ColorTokenName.AssetTypeScript => "assetType.script",
        ColorTokenName.AssetTypeOther => "assetType.other",
        ColorTokenName.ShadowColor => "shadow.color",
        ColorTokenName.Scrim => "scrim",
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    public static bool TryParse(string dotPath, out ColorTokenName name) =>
        ByDotPath.TryGetValue(dotPath, out name);
}

public readonly record struct SurfaceColors(
    UiColor App,
    UiColor Input,
    UiColor Panel,
    UiColor Raised,
    UiColor Overlay,
    UiColor Control);

public readonly record struct TextColors(
    UiColor Primary,
    UiColor Secondary,
    UiColor Tertiary,
    UiColor Disabled,
    UiColor OnAccent);

public readonly record struct StateColors(UiColor Hover, UiColor Press);

public readonly record struct BorderColors(UiColor Subtle, UiColor Default, UiColor Strong);

public readonly record struct AccentColors(UiColor Base, UiColor Text, UiColor Solid, UiColor Muted);

public readonly record struct FocusColors(UiColor Ring);

public readonly record struct SelectionColors(UiColor Focused, UiColor Unfocused);

public readonly record struct PlayColors(UiColor Running, UiColor Paused);

public readonly record struct StatusColors(
    UiColor Success,
    UiColor Warning,
    UiColor Danger,
    UiColor Info,
    UiColor SuccessMuted,
    UiColor WarningMuted,
    UiColor DangerMuted,
    UiColor InfoMuted);

public readonly record struct ViewportColors(UiColor Selection, UiColor Active, UiColor Hover, UiColor Chrome);

public readonly record struct GizmoColors(UiColor X, UiColor Y, UiColor Z, UiColor Hover);

public readonly record struct AxisColors(UiColor X, UiColor Y, UiColor Z);

public readonly record struct AssetTypeColors(
    UiColor Scene,
    UiColor Mesh,
    UiColor Material,
    UiColor Texture,
    UiColor Animation,
    UiColor Audio,
    UiColor Vfx,
    UiColor Script,
    UiColor Other);

public readonly record struct ShadowColors(UiColor Color);

/// <summary>Semantic color tokens derived from theme seeds.</summary>
public sealed record ColorTokens(
    SurfaceColors Surface,
    TextColors Text,
    StateColors State,
    BorderColors Border,
    AccentColors Accent,
    FocusColors Focus,
    SelectionColors Selection,
    PlayColors Play,
    StatusColors Status,
    ViewportColors Viewport,
    GizmoColors Gizmo,
    AxisColors Axis,
    AssetTypeColors AssetType,
    ShadowColors Shadow,
    UiColor Scrim)
{
    public UiColor Get(ColorTokenName name) => name switch
    {
        ColorTokenName.SurfaceApp => Surface.App,
        ColorTokenName.SurfaceInput => Surface.Input,
        ColorTokenName.SurfacePanel => Surface.Panel,
        ColorTokenName.SurfaceRaised => Surface.Raised,
        ColorTokenName.SurfaceOverlay => Surface.Overlay,
        ColorTokenName.SurfaceControl => Surface.Control,
        ColorTokenName.TextPrimary => Text.Primary,
        ColorTokenName.TextSecondary => Text.Secondary,
        ColorTokenName.TextTertiary => Text.Tertiary,
        ColorTokenName.TextDisabled => Text.Disabled,
        ColorTokenName.TextOnAccent => Text.OnAccent,
        ColorTokenName.StateHover => State.Hover,
        ColorTokenName.StatePress => State.Press,
        ColorTokenName.BorderSubtle => Border.Subtle,
        ColorTokenName.BorderDefault => Border.Default,
        ColorTokenName.BorderStrong => Border.Strong,
        ColorTokenName.AccentBase => Accent.Base,
        ColorTokenName.AccentText => Accent.Text,
        ColorTokenName.AccentSolid => Accent.Solid,
        ColorTokenName.AccentMuted => Accent.Muted,
        ColorTokenName.FocusRing => Focus.Ring,
        ColorTokenName.SelectionFocused => Selection.Focused,
        ColorTokenName.SelectionUnfocused => Selection.Unfocused,
        ColorTokenName.PlayRunning => Play.Running,
        ColorTokenName.PlayPaused => Play.Paused,
        ColorTokenName.StatusSuccess => Status.Success,
        ColorTokenName.StatusWarning => Status.Warning,
        ColorTokenName.StatusDanger => Status.Danger,
        ColorTokenName.StatusInfo => Status.Info,
        ColorTokenName.StatusSuccessMuted => Status.SuccessMuted,
        ColorTokenName.StatusWarningMuted => Status.WarningMuted,
        ColorTokenName.StatusDangerMuted => Status.DangerMuted,
        ColorTokenName.StatusInfoMuted => Status.InfoMuted,
        ColorTokenName.ViewportSelection => Viewport.Selection,
        ColorTokenName.ViewportActive => Viewport.Active,
        ColorTokenName.ViewportHover => Viewport.Hover,
        ColorTokenName.ViewportChrome => Viewport.Chrome,
        ColorTokenName.GizmoX => Gizmo.X,
        ColorTokenName.GizmoY => Gizmo.Y,
        ColorTokenName.GizmoZ => Gizmo.Z,
        ColorTokenName.GizmoHover => Gizmo.Hover,
        ColorTokenName.AxisX => Axis.X,
        ColorTokenName.AxisY => Axis.Y,
        ColorTokenName.AxisZ => Axis.Z,
        ColorTokenName.AssetTypeScene => AssetType.Scene,
        ColorTokenName.AssetTypeMesh => AssetType.Mesh,
        ColorTokenName.AssetTypeMaterial => AssetType.Material,
        ColorTokenName.AssetTypeTexture => AssetType.Texture,
        ColorTokenName.AssetTypeAnimation => AssetType.Animation,
        ColorTokenName.AssetTypeAudio => AssetType.Audio,
        ColorTokenName.AssetTypeVfx => AssetType.Vfx,
        ColorTokenName.AssetTypeScript => AssetType.Script,
        ColorTokenName.AssetTypeOther => AssetType.Other,
        ColorTokenName.ShadowColor => Shadow.Color,
        ColorTokenName.Scrim => Scrim,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };
}

/// <summary>One WCAG contrast floor measured against derived (and overridden) tokens.</summary>
public readonly record struct ContrastCheck(
    ColorTokenName Fg,
    ColorTokenName Bg,
    double Ratio,
    double Floor,
    bool Pass);

/// <summary>Derived <see cref="ColorTokens"/> and their 34 WCAG contrast measurements.</summary>
public readonly record struct DerivedColors(ColorTokens Color, ImmutableArray<ContrastCheck> Contrast);

/// <summary>Derives all 55 semantic color tokens from <see cref="ThemeSeeds"/> and checks all 34 WCAG floors.</summary>
public static class ColorTokenDerivation
{
    private static readonly (ColorTokenName Fg, ColorTokenName Bg, double Floor)[] Floors =
    [
        (ColorTokenName.TextPrimary, ColorTokenName.SurfacePanel, 7.0),
        (ColorTokenName.TextPrimary, ColorTokenName.SurfaceApp, 4.5),
        (ColorTokenName.TextPrimary, ColorTokenName.SurfaceInput, 4.5),
        (ColorTokenName.TextPrimary, ColorTokenName.SurfaceRaised, 4.5),
        (ColorTokenName.TextPrimary, ColorTokenName.SurfaceOverlay, 4.5),
        (ColorTokenName.TextPrimary, ColorTokenName.SurfaceControl, 4.5),
        (ColorTokenName.TextSecondary, ColorTokenName.SurfacePanel, 4.5),
        (ColorTokenName.TextSecondary, ColorTokenName.SurfaceControl, 3.0),
        (ColorTokenName.TextTertiary, ColorTokenName.SurfacePanel, 3.0),
        (ColorTokenName.TextOnAccent, ColorTokenName.AccentSolid, 4.5),
        (ColorTokenName.AccentBase, ColorTokenName.SurfaceApp, 3.0),
        (ColorTokenName.FocusRing, ColorTokenName.SurfaceApp, 3.0),
        (ColorTokenName.AccentBase, ColorTokenName.SurfacePanel, 3.0),
        (ColorTokenName.FocusRing, ColorTokenName.SurfacePanel, 3.0),
        (ColorTokenName.AccentBase, ColorTokenName.SurfaceControl, 3.0),
        (ColorTokenName.FocusRing, ColorTokenName.SurfaceControl, 3.0),
        (ColorTokenName.AccentText, ColorTokenName.SurfacePanel, 4.5),
        (ColorTokenName.AccentText, ColorTokenName.SurfaceRaised, 4.5),
        (ColorTokenName.TextPrimary, ColorTokenName.SelectionFocused, 4.5),
        (ColorTokenName.TextPrimary, ColorTokenName.SelectionUnfocused, 4.5),
        (ColorTokenName.StatusSuccess, ColorTokenName.SurfacePanel, 4.5),
        (ColorTokenName.StatusSuccess, ColorTokenName.SurfaceRaised, 4.5),
        (ColorTokenName.StatusWarning, ColorTokenName.SurfacePanel, 4.5),
        (ColorTokenName.StatusWarning, ColorTokenName.SurfaceRaised, 4.5),
        (ColorTokenName.StatusDanger, ColorTokenName.SurfacePanel, 4.5),
        (ColorTokenName.StatusDanger, ColorTokenName.SurfaceRaised, 4.5),
        (ColorTokenName.StatusInfo, ColorTokenName.SurfacePanel, 4.5),
        (ColorTokenName.StatusInfo, ColorTokenName.SurfaceRaised, 4.5),
        (ColorTokenName.AxisX, ColorTokenName.SurfacePanel, 3.0),
        (ColorTokenName.AxisX, ColorTokenName.SurfaceControl, 3.0),
        (ColorTokenName.AxisY, ColorTokenName.SurfacePanel, 3.0),
        (ColorTokenName.AxisY, ColorTokenName.SurfaceControl, 3.0),
        (ColorTokenName.AxisZ, ColorTokenName.SurfacePanel, 3.0),
        (ColorTokenName.AxisZ, ColorTokenName.SurfaceControl, 3.0),
    ];

    public static DerivedColors Derive(
        ThemeSeeds seeds,
        IReadOnlyDictionary<ColorTokenName, UiColor>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(seeds);
        var dark = seeds.Mode == ThemeMode.Dark;
        var c = Math.Clamp(seeds.Contrast, 0.0, 1.0);
        var hue = seeds.Base.Hue;
        var chroma = seeds.Base.Chroma;
        UiColor Neutral(double l, double a = 1.0) => ColorMath.FromOklch(l, chroma, hue, a);
        double Pick(double d, double l) => dark ? d : l;
        var dir = dark ? 1.0 : -1.0;

        var step = 0.028 + 0.024 * c;
        var l0 = 0.185 - 0.04 * c;
        var p = 0.995 - 0.01 * c;
        var surface = new SurfaceColors(
            App: Neutral(dark ? l0 : p - 1.75 * step),
            Input: Neutral(dark ? l0 + 0.75 * step : p - 0.5 * step),
            Panel: Neutral(dark ? l0 + 1.5 * step : p),
            Raised: Neutral(dark ? l0 + 2.5 * step : p - 0.75 * step),
            Overlay: Neutral(dark ? l0 + 2.5 * step : Math.Min(1.0, p + 0.01)),
            Control: Neutral(dark ? l0 + 3.5 * step : p - 1.5 * step));

        var inkL = Pick(0.985, 0.2);
        var textPrimary = LiftText(inkL, chroma, hue, Pick(0.88, 0.9) + 0.1 * c, dir, [
            (surface.Panel, 7.0),
            (surface.App, 4.5),
            (surface.Input, 4.5),
            (surface.Panel, 4.5),
            (surface.Raised, 4.5),
            (surface.Overlay, 4.5),
            (surface.Control, 4.5),
        ]);
        var text = new TextColors(
            Primary: textPrimary,
            Secondary: LiftText(inkL, chroma, hue, Pick(0.58, 0.62) + 0.12 * c, dir, [
                (surface.Panel, 4.5),
                (surface.Control, 3.0),
            ]),
            Tertiary: LiftText(inkL, chroma, hue, Pick(0.4, 0.46) + 0.12 * c, dir, [
                (surface.Panel, 3.0),
            ]),
            Disabled: ColorMath.FromOklch(inkL, chroma, hue, Round2(Pick(0.26, 0.28) + 0.08 * c)),
            OnAccent: UiColor.White);

        UiColor Veil(double a) => dark ? new UiColor(1.0, 1.0, 1.0, a) : new UiColor(0.0, 0.0, 0.0, a);
        var state = new StateColors(
            Hover: Veil(Pick(0.05, 0.04) + 0.02 * c),
            Press: Veil(Pick(0.09, 0.08) + 0.04 * c));
        var border = new BorderColors(
            Subtle: Veil(Pick(0.05, 0.06) + 0.04 * c),
            Default: Veil(Pick(0.09, 0.1) + 0.06 * c),
            Strong: Veil(Pick(0.16, 0.2) + 0.1 * c));

        var (aL, aC, aH, _) = ColorMath.ToOklch(seeds.Accent);
        var accentBase = MoveLightness(aL, aC, aH, dir, [
            (surface.App, 3.0),
            (surface.Panel, 3.0),
            (surface.Control, 3.0),
        ]);
        var accent = new AccentColors(
            Base: accentBase,
            Text: MoveLightness(aL, aC, aH, dir, [
                (surface.Panel, 4.5),
                (surface.Raised, 4.5),
            ]),
            Solid: SolidUnderWhite(Math.Min(aL, Pick(0.58, 0.55)), aC, aH),
            Muted: ColorMath.WithAlpha(accentBase, Pick(0.16, 0.12)));

        var selection = new SelectionColors(
            Focused: LowerFillAlpha(ColorMath.WithAlpha(accentBase, Pick(0.28, 0.18)), surface.Panel, textPrimary, 4.5),
            Unfocused: LowerFillAlpha(Veil(Pick(0.1, 0.07)), surface.Panel, textPrimary, 4.5));

        UiColor StatusColor(double h, double ch) => MoveLightness(Pick(0.76, 0.52), ch, h, dir, [
            (surface.Panel, 4.5),
            (surface.Raised, 4.5),
        ]);
        var success = StatusColor(150.0, 0.14);
        var warning = StatusColor(75.0, 0.15);
        var danger = StatusColor(25.0, 0.17);
        var info = StatusColor(245.0, 0.11);
        var muted = Pick(0.14, 0.12);

        var (hL, hC, hH, _) = ColorMath.ToOklch(seeds.Highlight);
        var highlight = ColorMath.FromOklch(hL, hC, hH);
        var active = ColorMath.FromOklch(Math.Min(hL + 0.12, 0.92), 0.85 * hC, hH + 15.0);

        UiColor AxisColor(double h, double ch) => MoveLightness(Pick(0.7, 0.55), ch, h, dir, [
            (surface.Panel, 3.0),
            (surface.Control, 3.0),
        ]);
        // Lightness is staggered so hues confused by protan or deutan vision stay apart.
        UiColor AssetColor(double h, double d, double l) => ColorMath.FromOklch(Pick(d, l), 0.1, h);

        var derived = new ColorTokens(
            Surface: surface,
            Text: text,
            State: state,
            Border: border,
            Accent: accent,
            Focus: new FocusColors(accentBase),
            Selection: selection,
            Play: new PlayColors(accentBase, warning),
            Status: new StatusColors(
                Success: success,
                Warning: warning,
                Danger: danger,
                Info: info,
                SuccessMuted: ColorMath.WithAlpha(success, muted),
                WarningMuted: ColorMath.WithAlpha(warning, muted),
                DangerMuted: ColorMath.WithAlpha(danger, muted),
                InfoMuted: ColorMath.WithAlpha(info, muted)),
            Viewport: new ViewportColors(
                Selection: highlight,
                Active: active,
                Hover: ColorMath.WithAlpha(highlight, 0.5),
                Chrome: ColorMath.WithAlpha(surface.Panel, Pick(0.72, 0.8))),
            Gizmo: new GizmoColors(
                X: ColorMath.FromOklch(0.66, 0.21, 27.0),
                Y: ColorMath.FromOklch(0.78, 0.2, 140.0),
                Z: ColorMath.FromOklch(0.64, 0.19, 255.0),
                Hover: active),
            Axis: new AxisColors(
                X: AxisColor(25.0, 0.19),
                Y: AxisColor(140.0, 0.18),
                Z: AxisColor(255.0, 0.17)),
            AssetType: new AssetTypeColors(
                Scene: AssetColor(285.0, 0.66, 0.48),
                Mesh: AssetColor(200.0, 0.72, 0.48),
                Material: AssetColor(150.0, 0.84, 0.6),
                Texture: AssetColor(330.0, 0.6, 0.42),
                Animation: AssetColor(75.0, 0.78, 0.42),
                Audio: AssetColor(30.0, 0.72, 0.48),
                Vfx: AssetColor(110.0, 0.6, 0.54),
                Script: AssetColor(245.0, 0.84, 0.6),
                Other: text.Tertiary),
            Shadow: new ShadowColors(dark ? UiColor.Black : ColorMath.FromOklch(0.25, 2.0 * chroma, hue)),
            Scrim: dark ? new UiColor(0.0, 0.0, 0.0, 0.5) : Neutral(0.2, 0.28));

        var color = overrides is { Count: > 0 } ? ApplyOverrides(derived, overrides) : derived;
        return new DerivedColors(color, MeasureFloors(color));
    }

    private static double Round2(double v) => Math.Floor(v * 100.0 + 0.5) / 100.0;

    private static bool Passes(UiColor fg, ReadOnlySpan<(UiColor Bg, double Floor)> floors)
    {
        foreach (var (bg, floor) in floors)
        {
            if (ColorMath.ContrastRatio(fg, bg) < floor)
            {
                return false;
            }
        }
        return true;
    }

    private static UiColor LiftText(
        double inkL,
        double c,
        double h,
        double alpha,
        double dir,
        ReadOnlySpan<(UiColor Bg, double Floor)> floors)
    {
        var l = inkL;
        var a = Round2(alpha);
        var color = ColorMath.FromOklch(l, c, h, a);
        while (!Passes(color, floors) && a < 1.0)
        {
            a = Round2(a + 0.01);
            color = ColorMath.FromOklch(l, c, h, a);
        }
        while (!Passes(color, floors) && l > 0.0 && l < 1.0)
        {
            l = Math.Clamp(l + dir * 0.005, 0.0, 1.0);
            color = ColorMath.FromOklch(l, c, h, a);
        }
        return color;
    }

    private static UiColor MoveLightness(
        double l,
        double c,
        double h,
        double dir,
        ReadOnlySpan<(UiColor Bg, double Floor)> floors)
    {
        var lightness = l;
        var color = ColorMath.FromOklch(lightness, c, h);
        while (!Passes(color, floors) && lightness > 0.0 && lightness < 1.0)
        {
            lightness = Math.Clamp(lightness + dir * 0.005, 0.0, 1.0);
            color = ColorMath.FromOklch(lightness, c, h);
        }
        return color;
    }

    private static UiColor LowerFillAlpha(UiColor fill, UiColor bg, UiColor fg, double floor)
    {
        var a = fill.A;
        var color = fill;
        while (ColorMath.ContrastRatio(fg, ColorMath.Composite(color, bg)) < floor && a > 0.0)
        {
            a = Math.Max(0.0, Round2(a - 0.01));
            color = ColorMath.WithAlpha(fill, a);
        }
        return color;
    }

    private static UiColor SolidUnderWhite(double l, double c, double h)
    {
        var lightness = l;
        var color = ColorMath.FromOklch(lightness, c, h);
        while (ColorMath.ContrastRatio(UiColor.White, color) < 4.5 && lightness > 0.0)
        {
            lightness = Math.Max(0.0, lightness - 0.005);
            color = ColorMath.FromOklch(lightness, c, h);
        }
        return color;
    }

    private static ColorTokens ApplyOverrides(
        ColorTokens derived,
        IReadOnlyDictionary<ColorTokenName, UiColor> overrides)
    {
        var current = derived;
        foreach (var (name, value) in overrides)
        {
            current = name switch
            {
                ColorTokenName.SurfaceApp => current with { Surface = current.Surface with { App = value } },
                ColorTokenName.SurfaceInput => current with { Surface = current.Surface with { Input = value } },
                ColorTokenName.SurfacePanel => current with { Surface = current.Surface with { Panel = value } },
                ColorTokenName.SurfaceRaised => current with { Surface = current.Surface with { Raised = value } },
                ColorTokenName.SurfaceOverlay => current with { Surface = current.Surface with { Overlay = value } },
                ColorTokenName.SurfaceControl => current with { Surface = current.Surface with { Control = value } },
                ColorTokenName.TextPrimary => current with { Text = current.Text with { Primary = value } },
                ColorTokenName.TextSecondary => current with { Text = current.Text with { Secondary = value } },
                ColorTokenName.TextTertiary => current with { Text = current.Text with { Tertiary = value } },
                ColorTokenName.TextDisabled => current with { Text = current.Text with { Disabled = value } },
                ColorTokenName.TextOnAccent => current with { Text = current.Text with { OnAccent = value } },
                ColorTokenName.StateHover => current with { State = current.State with { Hover = value } },
                ColorTokenName.StatePress => current with { State = current.State with { Press = value } },
                ColorTokenName.BorderSubtle => current with { Border = current.Border with { Subtle = value } },
                ColorTokenName.BorderDefault => current with { Border = current.Border with { Default = value } },
                ColorTokenName.BorderStrong => current with { Border = current.Border with { Strong = value } },
                ColorTokenName.AccentBase => current with { Accent = current.Accent with { Base = value } },
                ColorTokenName.AccentText => current with { Accent = current.Accent with { Text = value } },
                ColorTokenName.AccentSolid => current with { Accent = current.Accent with { Solid = value } },
                ColorTokenName.AccentMuted => current with { Accent = current.Accent with { Muted = value } },
                ColorTokenName.FocusRing => current with { Focus = current.Focus with { Ring = value } },
                ColorTokenName.SelectionFocused => current with { Selection = current.Selection with { Focused = value } },
                ColorTokenName.SelectionUnfocused => current with { Selection = current.Selection with { Unfocused = value } },
                ColorTokenName.PlayRunning => current with { Play = current.Play with { Running = value } },
                ColorTokenName.PlayPaused => current with { Play = current.Play with { Paused = value } },
                ColorTokenName.StatusSuccess => current with { Status = current.Status with { Success = value } },
                ColorTokenName.StatusWarning => current with { Status = current.Status with { Warning = value } },
                ColorTokenName.StatusDanger => current with { Status = current.Status with { Danger = value } },
                ColorTokenName.StatusInfo => current with { Status = current.Status with { Info = value } },
                ColorTokenName.StatusSuccessMuted => current with { Status = current.Status with { SuccessMuted = value } },
                ColorTokenName.StatusWarningMuted => current with { Status = current.Status with { WarningMuted = value } },
                ColorTokenName.StatusDangerMuted => current with { Status = current.Status with { DangerMuted = value } },
                ColorTokenName.StatusInfoMuted => current with { Status = current.Status with { InfoMuted = value } },
                ColorTokenName.ViewportSelection => current with { Viewport = current.Viewport with { Selection = value } },
                ColorTokenName.ViewportActive => current with { Viewport = current.Viewport with { Active = value } },
                ColorTokenName.ViewportHover => current with { Viewport = current.Viewport with { Hover = value } },
                ColorTokenName.ViewportChrome => current with { Viewport = current.Viewport with { Chrome = value } },
                ColorTokenName.GizmoX => current with { Gizmo = current.Gizmo with { X = value } },
                ColorTokenName.GizmoY => current with { Gizmo = current.Gizmo with { Y = value } },
                ColorTokenName.GizmoZ => current with { Gizmo = current.Gizmo with { Z = value } },
                ColorTokenName.GizmoHover => current with { Gizmo = current.Gizmo with { Hover = value } },
                ColorTokenName.AxisX => current with { Axis = current.Axis with { X = value } },
                ColorTokenName.AxisY => current with { Axis = current.Axis with { Y = value } },
                ColorTokenName.AxisZ => current with { Axis = current.Axis with { Z = value } },
                ColorTokenName.AssetTypeScene => current with { AssetType = current.AssetType with { Scene = value } },
                ColorTokenName.AssetTypeMesh => current with { AssetType = current.AssetType with { Mesh = value } },
                ColorTokenName.AssetTypeMaterial => current with { AssetType = current.AssetType with { Material = value } },
                ColorTokenName.AssetTypeTexture => current with { AssetType = current.AssetType with { Texture = value } },
                ColorTokenName.AssetTypeAnimation => current with { AssetType = current.AssetType with { Animation = value } },
                ColorTokenName.AssetTypeAudio => current with { AssetType = current.AssetType with { Audio = value } },
                ColorTokenName.AssetTypeVfx => current with { AssetType = current.AssetType with { Vfx = value } },
                ColorTokenName.AssetTypeScript => current with { AssetType = current.AssetType with { Script = value } },
                ColorTokenName.AssetTypeOther => current with { AssetType = current.AssetType with { Other = value } },
                ColorTokenName.ShadowColor => current with { Shadow = current.Shadow with { Color = value } },
                ColorTokenName.Scrim => current with { Scrim = value },
                _ => throw new ArgumentOutOfRangeException(nameof(overrides), name, null),
            };
        }
        return current;
    }

    private static ImmutableArray<ContrastCheck> MeasureFloors(ColorTokens color)
    {
        var builder = ImmutableArray.CreateBuilder<ContrastCheck>(Floors.Length);
        foreach (var (fg, bg, floor) in Floors)
        {
            var back = color.Get(bg);
            var opaqueBack = back.A < 1.0 ? ColorMath.Composite(back, color.Surface.Panel) : back;
            var ratio = ColorMath.ContrastRatio(color.Get(fg), opaqueBack);
            builder.Add(new ContrastCheck(fg, bg, ratio, floor, ratio >= floor));
        }
        return builder.MoveToImmutable();
    }
}
