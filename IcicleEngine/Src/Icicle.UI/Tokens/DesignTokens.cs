using System.Collections.Immutable;

namespace Icicle.UI.Tokens;

public readonly record struct FillRecipe(UiColor Fill, UiColor Hover, UiColor Press, UiColor Text);

public readonly record struct ButtonTokens(
    UiColor Fill,
    UiColor Hover,
    UiColor Press,
    UiColor Text,
    double Height,
    double Radius,
    double PadX);

public readonly record struct InputTokens(
    UiColor Fill,
    UiColor Border,
    UiColor BorderHover,
    UiColor Text,
    UiColor Placeholder,
    double Height,
    double Radius);

public readonly record struct TabTokens(
    UiColor Text,
    UiColor TextActive,
    UiColor Indicator,
    double Height);

public readonly record struct RowTokens(
    UiColor Hover,
    UiColor Selected,
    double Height,
    double Radius,
    double Inset);

public readonly record struct OverlayTokens(UiColor Fill, UiColor Border, double Radius);

public readonly record struct PaletteTokens(double Input, double Row);

public readonly record struct HeaderTokens(double Control, UiColor ControlBg);

/// <summary>Widget recipes composed from semantic tokens.</summary>
public sealed record ComponentTokens(
    ButtonTokens Button,
    FillRecipe ButtonPrimary,
    FillRecipe ButtonGhost,
    InputTokens Input,
    TabTokens Tab,
    RowTokens Row,
    OverlayTokens Overlay,
    PaletteTokens Palette,
    HeaderTokens Header);

public enum InteractionState
{
    Hover,
    Press,
}

public enum ElevationLevel
{
    Low,
    Mid,
    High,
}

/// <summary>Immutable resolved design token set for one theme, density, and motion preference.</summary>
public sealed record DesignTokens(
    ThemeDefinition Theme,
    Density Density,
    bool ReduceMotion,
    ColorTokens Color,
    SizeTokens Size,
    SpaceTokens Space,
    TypeTokens Type,
    RadiusTokens Radius,
    StrokeTokens Stroke,
    BlurTokens Blur,
    ElevationTokens Elevation,
    MotionTokens Motion,
    ComponentTokens Component)
{
    public static DesignTokens Resolve(
        ThemeDefinition theme,
        Density density = Density.Default,
        bool reduceMotion = false)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var color = ColorTokenDerivation.Derive(theme.Seeds, theme.Overrides).Color;
        var size = ScaleTokens.Size(density);
        return new DesignTokens(
            Theme: theme,
            Density: density,
            ReduceMotion: reduceMotion,
            Color: color,
            Size: size,
            Space: ScaleTokens.Space,
            Type: ScaleTokens.Type,
            Radius: ScaleTokens.Radius,
            Stroke: ScaleTokens.Stroke,
            Blur: ScaleTokens.Blur,
            Elevation: ScaleTokens.Elevation(theme.Seeds.Mode),
            Motion: ScaleTokens.Motion(reduceMotion),
            Component: BuildComponentTokens(color, size, theme.Seeds.Mode));
    }

    /// <summary>Composites the hover or press veil over <paramref name="fill"/>.</summary>
    public UiColor StateColor(UiColor fill, InteractionState state)
    {
        var veil = state == InteractionState.Hover ? Color.State.Hover : Color.State.Press;
        return ColorMath.Composite(veil, fill);
    }

    /// <summary>Shadow layers for a floating surface tinted by the theme's shadow color.</summary>
    public ImmutableArray<UiShadow> ElevationShadows(ElevationLevel level)
    {
        var layers = level switch
        {
            ElevationLevel.Low => Elevation.Low,
            ElevationLevel.Mid => Elevation.Mid,
            ElevationLevel.High => Elevation.High,
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, null),
        };
        var (r, g, b, _) = Color.Shadow.Color;
        var builder = ImmutableArray.CreateBuilder<UiShadow>(layers.Length);
        foreach (var layer in layers)
        {
            builder.Add(new UiShadow(layer.X, layer.Y, layer.Blur, layer.Spread, new UiColor(r, g, b, layer.Alpha)));
        }
        return builder.MoveToImmutable();
    }

    private static ComponentTokens BuildComponentTokens(ColorTokens color, SizeTokens size, ThemeMode mode)
    {
        FillRecipe Fill(UiColor baseColor, UiColor text) => new(
            Fill: baseColor,
            Hover: ColorMath.Composite(color.State.Hover, baseColor),
            Press: ColorMath.Composite(color.State.Press, baseColor),
            Text: text);

        var buttonFill = Fill(color.Surface.Control, color.Text.Primary);
        return new ComponentTokens(
            Button: new ButtonTokens(
                buttonFill.Fill,
                buttonFill.Hover,
                buttonFill.Press,
                buttonFill.Text,
                Height: size.Control,
                Radius: ScaleTokens.Radius.Sm,
                PadX: size.Pad.ControlX),
            ButtonPrimary: Fill(color.Accent.Solid, color.Text.OnAccent),
            ButtonGhost: new FillRecipe(UiColor.Transparent, color.State.Hover, color.State.Press, color.Text.Secondary),
            Input: new InputTokens(
                Fill: color.Surface.Input,
                Border: color.Border.Default,
                BorderHover: color.Border.Strong,
                Text: color.Text.Primary,
                Placeholder: color.Text.Tertiary,
                Height: size.Control,
                Radius: ScaleTokens.Radius.Sm),
            Tab: new TabTokens(
                Text: color.Text.Secondary,
                TextActive: color.Text.Primary,
                Indicator: color.Accent.Base,
                Height: size.Tab),
            Row: new RowTokens(
                Hover: color.State.Hover,
                Selected: color.Selection.Focused,
                Height: size.Row,
                Radius: ScaleTokens.Radius.Sm,
                Inset: ScaleTokens.Space[1]),
            Overlay: new OverlayTokens(color.Surface.Overlay, color.Border.Default, ScaleTokens.Radius.Md),
            Palette: new PaletteTokens(Input: 40, Row: size.FieldRow),
            Header: new HeaderTokens(
                Control: size.Control + 4,
                ControlBg: mode == ThemeMode.Dark ? color.Surface.Control : color.Surface.Panel));
    }
}
