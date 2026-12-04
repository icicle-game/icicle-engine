using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Icicle.UI.Tokens;

public enum ThemeMode
{
    Dark,
    Light,
}

public enum ThemeSource
{
    Builtin,
    User,
}

/// <summary>Hue <c>[0, 360)</c> and chroma <c>[0, 0.04]</c> shared by every neutral color.</summary>
public readonly record struct NeutralBase(double Hue, double Chroma);

/// <summary>The five inputs from which every semantic color token of a theme is derived.</summary>
public sealed record ThemeSeeds(
    ThemeMode Mode,
    NeutralBase Base,
    UiColor Accent,
    UiColor Highlight,
    double Contrast);

public sealed record ThemeDefinition(
    string Id,
    string Name,
    ThemeSource Source,
    ThemeSeeds Seeds,
    IReadOnlyDictionary<ColorTokenName, UiColor> Overrides);

/// <summary>Built-in UI themes.</summary>
public static class Themes
{
    public const string DefaultThemeId = "glacier";

    private static readonly IReadOnlyDictionary<ColorTokenName, UiColor> EmptyOverrides =
        FrozenDictionary<ColorTokenName, UiColor>.Empty;

    private static readonly ThemeSeeds GlacierSeeds = new(
        Mode: ThemeMode.Dark,
        Base: new NeutralBase(250.0, 0.01),
        Accent: ColorMath.FromOklch(0.7, 0.14, 235.0),
        Highlight: ColorMath.FromOklch(0.72, 0.17, 55.0),
        Contrast: 0.5);

    public static readonly ImmutableArray<ThemeDefinition> BuiltinThemes =
    [
        Builtin("glacier", "Glacier", GlacierSeeds),
        Builtin("glacier-light", "Glacier Light", GlacierSeeds with { Mode = ThemeMode.Light }),
        Builtin("basalt", "Basalt", GlacierSeeds with
        {
            Base = new NeutralBase(70.0, 0.01),
            Accent = ColorMath.FromOklch(0.74, 0.11, 165.0),
        }),
        Builtin("glacier-contrast", "Glacier High Contrast", new ThemeSeeds(
            Mode: ThemeMode.Dark,
            Base: new NeutralBase(250.0, 0.0),
            Accent: ColorMath.FromOklch(0.78, 0.15, 235.0),
            Highlight: ColorMath.FromOklch(0.78, 0.17, 55.0),
            Contrast: 1.0)),
    ];

    public static ThemeDefinition? BuiltinTheme(string id)
    {
        foreach (var theme in BuiltinThemes)
        {
            if (string.Equals(theme.Id, id, StringComparison.Ordinal))
            {
                return theme;
            }
        }
        return null;
    }

    private static ThemeDefinition Builtin(string id, string name, ThemeSeeds seeds) =>
        new(id, name, ThemeSource.Builtin, seeds, EmptyOverrides);
}
