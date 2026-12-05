using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.UI.Tests;

public sealed class TokensTests
{
    private static ThemeSeeds SeedsOf(string id) =>
        Themes.BuiltinTheme(id)?.Seeds ?? throw new InvalidOperationException($"Missing builtin theme {id}");

    private static string HexRgb(UiColor c) => ColorMath.ColorText(c)[..7].ToUpperInvariant();

    private static double ToLinear(double v) =>
        v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    private static double ToSrgb(double v)
    {
        var x = Math.Clamp(v, 0.0, 1.0);
        return x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1.0 / 2.4) - 0.055;
    }

    private static UiColor Dichromat(UiColor c, double[][] rows)
    {
        var r = ToLinear(c.R);
        var g = ToLinear(c.G);
        var b = ToLinear(c.B);
        return new UiColor(
            ToSrgb(rows[0][0] * r + rows[0][1] * g + rows[0][2] * b),
            ToSrgb(rows[1][0] * r + rows[1][1] * g + rows[1][2] * b),
            ToSrgb(rows[2][0] * r + rows[2][1] * g + rows[2][2] * b),
            c.A);
    }

    private static double LabDistance(UiColor x, UiColor y)
    {
        var a = ColorMath.ToOklab(x);
        var b = ColorMath.ToOklab(y);
        var dl = a.L - b.L;
        var da = a.A - b.A;
        var db = a.B - b.B;
        return Math.Sqrt(dl * dl + da * da + db * db);
    }

    [Fact]
    public void OklchConvertsToExpectedSrgbHex()
    {
        Assert.Equal("#24abe8ff", ColorMath.ColorText(ColorMath.FromOklch(0.7, 0.14, 235)));
        Assert.Equal("#000000ff", ColorMath.ColorText(ColorMath.FromOklch(0, 0, 0)));
        Assert.Equal("#ffffffff", ColorMath.ColorText(ColorMath.FromOklch(1, 0, 0)));
        Assert.Equal("#63636380", ColorMath.ColorText(ColorMath.FromOklch(0.5, 0, 0, 0.5)));
    }

    [Fact]
    public void OutOfGamutOklchKeepsLightnessAndHueAndBisectsChroma()
    {
        var mapped = ColorMath.FromOklch(0.9, 0.4, 25);
        Assert.InRange(mapped.R, 0.0, 1.0);
        Assert.InRange(mapped.G, 0.0, 1.0);
        Assert.InRange(mapped.B, 0.0, 1.0);
        var (l, c, h, _) = ColorMath.ToOklch(mapped);
        Assert.Equal(0.9, l, 3);
        Assert.Equal(25.0, h, 0);
        Assert.InRange(c, 0.05, 0.4);
    }

    [Fact]
    public void ToOklabMatchesReferenceValuesForSrgbPrimariesAndWhite()
    {
        (UiColor Srgb, double L, double A, double B)[] table =
        [
            (new UiColor(1, 1, 1, 1), 1.0, 0.0, 0.0),
            (new UiColor(1, 0, 0, 1), 0.627955, 0.224863, 0.125846),
            (new UiColor(0, 1, 0, 1), 0.86644, -0.233888, 0.179498),
            (new UiColor(0, 0, 1, 1), 0.452014, -0.032457, -0.311528),
        ];
        foreach (var (srgb, el, ea, eb) in table)
        {
            var (l, a, b, alpha) = ColorMath.ToOklab(srgb);
            Assert.Equal(el, l, 4);
            Assert.Equal(ea, a, 4);
            Assert.Equal(eb, b, 4);
            Assert.Equal(1.0, alpha);
        }
    }

    [Fact]
    public void ToOklchAndFromOklabRoundTrip()
    {
        var original = ColorMath.FromOklch(0.62, 0.11, 140, 0.25);
        var (l, c, h, a) = ColorMath.ToOklch(original);
        Assert.Equal(0.62, l, 6);
        Assert.Equal(0.11, c, 6);
        Assert.Equal(140.0, h, 4);
        Assert.Equal(0.25, a);

        var lab = ColorMath.ToOklab(original);
        var back = ColorMath.FromOklab(lab.L, lab.A, lab.B, lab.Alpha);
        Assert.Equal(original.R, back.R, 6);
        Assert.Equal(original.G, back.G, 6);
        Assert.Equal(original.B, back.B, 6);
        Assert.Equal(original.A, back.A);
    }

    [Fact]
    public void ParseColorReadsHexAndOklchAndRejectsMalformedInput()
    {
        Assert.Equal(new UiColor(1, 1, 1, 1), ColorMath.ParseColor("#fff"));
        Assert.Equal(new UiColor(1, 0, 0, 128.0 / 255.0), ColorMath.ParseColor("#FF000080"));
        Assert.Equal("#24abe8ff", ColorMath.ColorText(ColorMath.ParseColor("#24ABE8")!.Value));
        Assert.Equal("#24abe8ff", ColorMath.ColorText(ColorMath.ParseColor("oklch(0.70 0.14 235)")!.Value));
        Assert.Equal("#24abe880", ColorMath.ColorText(ColorMath.ParseColor("oklch(70% 0.14 235 / 0.5)")!.Value));
        Assert.Equal(ColorMath.FromOklch(1, 0, 0), ColorMath.ParseColor(" oklch( 1 0 0 ) "));

        string[] badInputs = ["", "#12", "#12345", "#ggg", "red", "oklch(0.5 0.1)", "oklch(a b c)", "rgb(0,0,0)"];
        foreach (var bad in badInputs)
        {
            Assert.Null(ColorMath.ParseColor(bad));
        }
    }

    [Fact]
    public void OklchTextUsesFewestDigitsThatRoundTripWithinTolerance()
    {
        Assert.Equal("oklch(0.70 0.14 235)", ColorMath.OklchText(ColorMath.FromOklch(0.7, 0.14, 235)));
        Assert.Equal("oklch(0.72 0.17 55 / 0.5)", ColorMath.OklchText(ColorMath.FromOklch(0.72, 0.17, 55, 0.5)));
        Assert.Equal("oklch(0.6234 0.0789 201.50)", ColorMath.OklchText(ColorMath.FromOklch(0.6234, 0.0789, 201.5)));

        foreach (var hex in new[] { "#3366cc", "#f3821d", "#000000", "#ffffff" })
        {
            var color = ColorMath.ParseColor(hex)!.Value;
            var again = ColorMath.ParseColor(ColorMath.OklchText(color))!.Value;
            Assert.Equal(color.R, again.R, 4);
            Assert.Equal(color.G, again.G, 4);
            Assert.Equal(color.B, again.B, 4);
            Assert.Equal(color.A, again.A, 4);
        }
    }

    [Fact]
    public void LinearColorCompositeAndContrastRatioMatchWcag2()
    {
        var lin = ColorMath.LinearColor(new UiColor(0.5, 0.04, 1.0, 0.4));
        Assert.Equal(Math.Pow((0.5 + 0.055) / 1.055, 2.4), lin.R, 9);
        Assert.Equal(0.04 / 12.92, lin.G, 9);
        Assert.Equal(1.0, lin.B, 9);
        Assert.Equal(0.4, lin.A);

        Assert.Equal(new UiColor(0.5, 0.5, 0.5, 1.0), ColorMath.Composite(new UiColor(1, 1, 1, 0.5), new UiColor(0, 0, 0, 1)));
        Assert.Equal(new UiColor(0, 0, 0, 0), ColorMath.Composite(UiColor.Transparent, UiColor.Transparent));

        Assert.Equal(21.0, ColorMath.ContrastRatio(UiColor.White, UiColor.Black), 6);
        Assert.Equal(21.0, ColorMath.ContrastRatio(UiColor.Black, UiColor.White), 6);
        Assert.Equal(4.48, ColorMath.ContrastRatio(ColorMath.ParseColor("#777777")!.Value, UiColor.White), 2);
        Assert.Equal(
            ColorMath.ContrastRatio(new UiColor(0.5, 0.5, 0.5, 1), UiColor.Black),
            ColorMath.ContrastRatio(new UiColor(1, 1, 1, 0.5), UiColor.Black),
            9);
    }

    [Fact]
    public void ColorTokenNamesHasExactly55UniqueDotPathsAndRoundTrips()
    {
        Assert.Equal(55, ColorTokenNames.All.Length);
        Assert.Equal(55, Enum.GetValues<ColorTokenName>().Length);

        var glacier = ColorTokenDerivation.Derive(SeedsOf("glacier")).Color;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in ColorTokenNames.All)
        {
            var path = token.ToDotPath();
            Assert.True(seen.Add(path), $"Duplicate dot path: {path}");
            Assert.True(ColorTokenNames.TryParse(path, out var parsed), $"Failed to parse: {path}");
            Assert.Equal(token, parsed);
            var value = glacier.Get(token);
            Assert.InRange(value.R, 0.0, 1.0);
            Assert.InRange(value.G, 0.0, 1.0);
            Assert.InRange(value.B, 0.0, 1.0);
            Assert.InRange(value.A, 0.0, 1.0);
        }

        Assert.False(ColorTokenNames.TryParse("surface.unknown", out _));
        Assert.Equal(glacier.Surface.Panel, glacier.Get(ColorTokenName.SurfacePanel));
        Assert.Equal(glacier.Scrim, glacier.Get(ColorTokenName.Scrim));
    }

    [Fact]
    public void GlacierAndGlacierLightDerivedColorsMatchReferenceValues()
    {
        var glacier = ColorTokenDerivation.Derive(SeedsOf("glacier")).Color;
        var light = ColorTokenDerivation.Derive(SeedsOf("glacier-light")).Color;

        static string[] Surfaces(ColorTokens c) =>
        [
            HexRgb(c.Surface.App),
            HexRgb(c.Surface.Input),
            HexRgb(c.Surface.Panel),
            HexRgb(c.Surface.Raised),
            HexRgb(c.Surface.Overlay),
            HexRgb(c.Surface.Control),
        ];

        Assert.Equal(["#0B0F13", "#121519", "#181C20", "#22262A", "#22262A", "#2B3034"], Surfaces(glacier));
        Assert.Equal(["#E0E5EB", "#F0F6FC", "#F9FCFF", "#EDF2F8", "#FFFFFF", "#E3E8EE"], Surfaces(light));

        Assert.Equal(
            [0.93, 0.64, 0.46, 0.30],
            [
                Math.Round(glacier.Text.Primary.A, 2),
                Math.Round(glacier.Text.Secondary.A, 2),
                Math.Round(glacier.Text.Tertiary.A, 2),
                Math.Round(glacier.Text.Disabled.A, 2),
            ]);
        Assert.Equal(
            [0.95, 0.68, 0.52, 0.32],
            [
                Math.Round(light.Text.Primary.A, 2),
                Math.Round(light.Text.Secondary.A, 2),
                Math.Round(light.Text.Tertiary.A, 2),
                Math.Round(light.Text.Disabled.A, 2),
            ]);
        Assert.Equal(HexRgb(glacier.Text.Primary), HexRgb(glacier.Text.Tertiary));
        Assert.Equal(UiColor.White, glacier.Text.OnAccent);

        Assert.Equal("#24ABE8", HexRgb(glacier.Accent.Base));
        Assert.Equal("#24ABE8", HexRgb(glacier.Accent.Text));
        Assert.Equal("#007EB0", HexRgb(glacier.Accent.Solid));
        Assert.Equal("#008BC1", HexRgb(light.Accent.Base));
        Assert.Equal("#0076A5", HexRgb(light.Accent.Text));
        Assert.Equal("#007BAB", HexRgb(light.Accent.Solid));
        Assert.Equal(glacier.Accent.Base, glacier.Focus.Ring);
        Assert.Equal(glacier.Accent.Base, glacier.Play.Running);
        Assert.Equal(glacier.Status.Warning, glacier.Play.Paused);
        Assert.Equal(0.16, glacier.Accent.Muted.A);
        Assert.Equal(0.12, light.Accent.Muted.A);

        Assert.Equal("#1B4458", HexRgb(ColorMath.Composite(glacier.Selection.Focused, glacier.Surface.Panel)));
        Assert.Equal("#CCE8F4", HexRgb(ColorMath.Composite(light.Selection.Focused, light.Surface.Panel)));
        Assert.Equal(
            ["#68CA80", "#E8A127", "#FF8A82", "#72B8F2"],
            [HexRgb(glacier.Status.Success), HexRgb(glacier.Status.Warning), HexRgb(glacier.Status.Danger), HexRgb(glacier.Status.Info)]);
        Assert.Equal(
            ["#0A7E3A", "#8D5E00", "#B63132", "#266EA4"],
            [HexRgb(light.Status.Success), HexRgb(light.Status.Warning), HexRgb(light.Status.Danger), HexRgb(light.Status.Info)]);
        Assert.Equal("#F3821D", HexRgb(glacier.Viewport.Selection));
        Assert.Equal("#FFBB69", HexRgb(glacier.Viewport.Active));
        Assert.Equal(glacier.Viewport.Active, glacier.Gizmo.Hover);
        Assert.Equal(0.5, glacier.Viewport.Hover.A);
        Assert.Equal(0.14, glacier.Status.SuccessMuted.A);
        Assert.Equal(glacier.Text.Tertiary, glacier.AssetType.Other);
    }

    [Fact]
    public void AllFourBuiltinThemesPassAll34WcagContrastFloors()
    {
        Assert.Equal("glacier", Themes.DefaultThemeId);
        Assert.Equal(
            [
                ("glacier", ThemeMode.Dark),
                ("glacier-light", ThemeMode.Light),
                ("basalt", ThemeMode.Dark),
                ("glacier-contrast", ThemeMode.Dark),
            ],
            Themes.BuiltinThemes.Select(t => (t.Id, t.Seeds.Mode)).ToArray());

        foreach (var theme in Themes.BuiltinThemes)
        {
            var derived = ColorTokenDerivation.Derive(theme.Seeds);
            Assert.Equal(34, derived.Contrast.Length);
            Assert.Empty(derived.Contrast.Where(c => !c.Pass));
        }

        var glacier = ColorTokenDerivation.Derive(SeedsOf("glacier"));
        var primaryOnPanel = glacier.Contrast.Single(c => c.Fg == ColorTokenName.TextPrimary && c.Bg == ColorTokenName.SurfacePanel);
        Assert.Equal(7.0, primaryOnPanel.Floor);
        Assert.Equal(14.27, primaryOnPanel.Ratio, 1);
    }

    [Fact]
    public void AssetTypeColorsStayDistinctUnderNormalProtanAndDeutanVision()
    {
        double[][] protan =
        [
            [0.152286, 1.052583, -0.204868],
            [0.114503, 0.786281, 0.099216],
            [-0.003882, -0.048116, 1.051998],
        ];
        double[][] deutan =
        [
            [0.367322, 0.860646, -0.227968],
            [0.280085, 0.672501, 0.047413],
            [-0.01182, 0.04294, 0.968881],
        ];
        Func<UiColor, UiColor>[] visions =
        [
            c => c,
            c => Dichromat(c, protan),
            c => Dichromat(c, deutan),
        ];

        foreach (var theme in Themes.BuiltinThemes)
        {
            var color = ColorTokenDerivation.Derive(theme.Seeds).Color;
            UiColor[] hues =
            [
                color.AssetType.Scene,
                color.AssetType.Mesh,
                color.AssetType.Material,
                color.AssetType.Texture,
                color.AssetType.Animation,
                color.AssetType.Audio,
                color.AssetType.Vfx,
                color.AssetType.Script,
            ];
            foreach (var hue in hues)
            {
                Assert.True(ColorMath.ContrastRatio(hue, color.Surface.Panel) > 3.0);
                Assert.True(ColorMath.ContrastRatio(hue, color.Surface.Raised) > 3.0);
            }

            foreach (var vision in visions)
            {
                for (var i = 0; i < hues.Length; i++)
                {
                    for (var j = i + 1; j < hues.Length; j++)
                    {
                        Assert.True(LabDistance(vision(hues[i]), vision(hues[j])) > 0.055);
                    }
                }
            }
        }
    }

    [Fact]
    public void RandomSeedsAlwaysPassAll34ContrastFloors()
    {
        uint state = 0x9e3779b9;
        double Rand()
        {
            state = unchecked(state * 1664525u + 1013904223u);
            return state / 4294967296.0;
        }

        for (var i = 0; i < 300; i++)
        {
            var seeds = new ThemeSeeds(
                Rand() < 0.5 ? ThemeMode.Dark : ThemeMode.Light,
                new NeutralBase(Rand() * 360.0, Rand() * 0.04),
                ColorMath.FromOklch(Rand(), Rand() * 0.37, Rand() * 360.0),
                ColorMath.FromOklch(Rand(), Rand() * 0.37, Rand() * 360.0),
                Rand());
            var failing = ColorTokenDerivation.Derive(seeds).Contrast.Where(c => !c.Pass).ToArray();
            Assert.Empty(failing);
        }
    }

    [Fact]
    public void OverridesReplaceDerivedTokensAndReportFailingContrast()
    {
        var overrides = new Dictionary<ColorTokenName, UiColor>
        {
            [ColorTokenName.TextSecondary] = new UiColor(1, 1, 1, 0.2),
        };
        var derived = ColorTokenDerivation.Derive(SeedsOf("glacier"), overrides);
        Assert.Equal(new UiColor(1, 1, 1, 0.2), derived.Color.Text.Secondary);
        Assert.Contains(derived.Contrast, c => !c.Pass && c.Fg == ColorTokenName.TextSecondary && c.Bg == ColorTokenName.SurfacePanel);
    }

    [Fact]
    public void DesignTokensResolveDensityMotionElevationAndComponentRecipes()
    {
        var glacier = Themes.BuiltinTheme("glacier")!;
        var light = Themes.BuiltinTheme("glacier-light")!;

        var normal = DesignTokens.Resolve(glacier, Density.Default, reduceMotion: false);
        var compact = DesignTokens.Resolve(glacier, Density.Compact, reduceMotion: false);
        var reduced = DesignTokens.Resolve(glacier, Density.Default, reduceMotion: true);
        var lit = DesignTokens.Resolve(light, Density.Default, reduceMotion: false);

        Assert.Equal([12, 14, 16, 20, 32], [normal.Size.IconXs, normal.Size.IconSm, normal.Size.Icon, normal.Size.IconToolbar, normal.Size.IconXl]);
        Assert.Equal([12, 14, 16, 16, 32], [compact.Size.IconXs, compact.Size.IconSm, compact.Size.Icon, compact.Size.IconToolbar, compact.Size.IconXl]);
        Assert.Equal([24.0, 24.0, 48.0, 12.0], [normal.Size.Row, normal.Size.Control, normal.Size.Header, normal.Size.Pad.Panel]);
        Assert.Equal([20.0, 20.0, 40.0, 8.0], [compact.Size.Row, compact.Size.Control, compact.Size.Header, compact.Size.Pad.Panel]);
        Assert.Equal(28.0, normal.Component.Header.Control);
        Assert.Equal(24.0, compact.Component.Header.Control);
        Assert.Equal(normal.Color.Surface.Control, normal.Component.Header.ControlBg);
        Assert.Equal(lit.Color.Surface.Panel, lit.Component.Header.ControlBg);
        Assert.Equal(normal.Type, compact.Type);
        Assert.Equal(new TypeToken(UiFontFamily.Sans, 12, 16, UiFontWeight.Normal), normal.Type.Body);
        Assert.Equal(UiFontFamily.Mono, normal.Type.Mono.FontFamily);

        Assert.Equal(25.0, normal.Motion.Hover.Lambda, 9);
        Assert.Equal(0.0, reduced.Motion.Enter.DurationMs);
        Assert.Equal(0.0, reduced.Motion.Layout.DurationMs);
        Assert.True(double.IsPositiveInfinity(reduced.Motion.Hover.Lambda));
        Assert.Equal(normal.Motion.Delay, reduced.Motion.Delay);

        Assert.Equal([0.2, 0.2], normal.Elevation.Mid.Select(l => l.Alpha).ToArray());
        Assert.Equal([0.12, 0.12], lit.Elevation.Mid.Select(l => l.Alpha).ToArray());
        Assert.Empty(normal.Elevation.None);

        var (sr, sg, sb, _) = lit.Color.Shadow.Color;
        var highShadows = lit.ElevationShadows(ElevationLevel.High);
        Assert.Equal<UiShadow>(
            [
                new UiShadow(0, 2, 4, 0, new UiColor(sr, sg, sb, 0.12)),
                new UiShadow(0, 12, 32, 0, new UiColor(sr, sg, sb, 0.168)),
            ],
            highShadows);

        var hover = normal.StateColor(normal.Color.Surface.Control, InteractionState.Hover);
        var press = normal.StateColor(normal.Color.Surface.Control, InteractionState.Press);
        Assert.Equal(1.0, hover.A);
        Assert.True(hover.R > normal.Color.Surface.Control.R);
        Assert.True(press.R > hover.R);
        Assert.Equal(normal.Color.State.Hover, normal.StateColor(UiColor.Transparent, InteractionState.Hover));

        Assert.Equal(0.0, normal.Space[0]);
        Assert.Equal(4.0, normal.Space[1]);
        Assert.Equal(48.0, normal.Space[12]);
        Assert.Equal(12.0, normal.Blur.ViewportChrome);
        Assert.Equal(9999.0, normal.Radius.Full);
        Assert.Equal(2.0, normal.Stroke.Focus);
    }
}
