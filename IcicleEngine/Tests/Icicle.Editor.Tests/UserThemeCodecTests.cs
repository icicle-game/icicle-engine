using Icicle.Editor.I18n;
using Icicle.Editor.Themes;
using Icicle.UI.Tokens;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class UserThemeCodecTests
{
    private const string FjordToml = """
        name = "Fjord"
        extends = "glacier"
        contrast = 0.6
        base = { hue = 220, chroma = 0.014 }
        accent = "oklch(0.72 0.12 200)"
        highlight = "#F3821D"

        [colors]
        "surface.panel" = "#161B21"
        """;

    private static ThemeEntry Find(IEnumerable<ThemeEntry> catalog, string id, ThemeSource? source = null) =>
        catalog.First(e => e.Id == id && (source is null || e.Source == source));

    private static IReadOnlyList<UserThemeFile> Files(params (string Id, string Text)[] items) =>
        items.Select(static x => new UserThemeFile(x.Id, x.Text, $"/themes/{x.Id}.toml")).ToArray();

    [Fact]
    public void BuiltinThemesComeFirstAndUserThemeInheritsAndOverrides()
    {
        var catalog = UserThemeCodec.ResolveThemeCatalog(Files(
            ("child", "extends = \"fjord\"\nbase = { chroma = 0.02 }\n[colors]\n\"text.secondary\" = \"#aaa\"\n\"surface.app\" = \"#111519ff\"\n"),
            ("fjord", FjordToml)));

        Assert.Equal<string>(
            ["glacier", "glacier-light", "basalt", "glacier-contrast", "child", "fjord"],
            catalog.Select(static e => e.Id));

        var fjord = Find(catalog, "fjord");
        Assert.Equal(ThemeEntryStatus.Ok, fjord.Status);
        Assert.Equal("Fjord", fjord.Name);
        Assert.Equal("/themes/fjord.toml", fjord.Path);
        Assert.Empty(fjord.Diagnostics);
        Assert.NotNull(fjord.Definition);
        Assert.Equal(ThemeMode.Dark, fjord.Definition!.Seeds.Mode);
        Assert.Equal(new NeutralBase(220.0, 0.014), fjord.Definition.Seeds.Base);
        Assert.Equal(0.6, fjord.Definition.Seeds.Contrast);
        Assert.Equal(ColorMath.FromOklch(0.72, 0.12, 200), fjord.Definition.Seeds.Accent);
        Assert.Equal(ColorMath.ParseColor("#F3821D"), fjord.Definition.Seeds.Highlight);
        Assert.Equal(ColorMath.ParseColor("#161B21"), fjord.Definition.Overrides[ColorTokenName.SurfacePanel]);

        var child = Find(catalog, "child");
        Assert.Equal(new NeutralBase(220.0, 0.02), child.Definition!.Seeds.Base);
        Assert.Equal(0.6, child.Definition.Seeds.Contrast);
        Assert.Equal(ColorMath.ParseColor("#161B21"), child.Definition.Overrides[ColorTokenName.SurfacePanel]);
        Assert.Equal(ColorMath.ParseColor("#aaa"), child.Definition.Overrides[ColorTokenName.TextSecondary]);
        Assert.Equal(ColorMath.ParseColor("#111519ff"), child.Definition.Overrides[ColorTokenName.SurfaceApp]);
    }

    [Fact]
    public void All15DiagnosticCodesAreProducedWithExpectedSeveritiesAndPaths()
    {
        var seen = new HashSet<ThemeDiagnosticCode>();

        var files = new List<(string Id, string Text)>
        {
            ("Bad Name", "mode = \"dark\"\n"),
            ("basalt", "mode = \"dark\"\n"),
            ("syntax-err", "mode = \"dark\"\nbase = { hue\n"),
            ("no-mode", "accent = \"#ff0000\"\n"),
            ("orphan", "extends = \"nowhere\"\n"),
            ("heir", "extends = \"syntax-err\"\n"),
            ("cyc-a", "extends = \"cyc-b\"\n"),
            ("cyc-b", "extends = \"cyc-a\"\n"),
            ("odd", """
                extends = "glacier"
                mode = "dim"
                contrast = 2
                base = { hue = 360, chroma = "lots", extraBase = 1 }
                accent = "teal-ish"
                highlight = 7
                sparkle = true
                [colors]
                "surface.app" = "nope"
                "surface.hologram" = "#ffffff"
                """),
            ("murky", "extends = \"glacier\"\n[colors]\n\"text.primary\" = \"#303438\"\n"),
            ("d0", "extends = \"d1\"\n"),
            ("d1", "extends = \"d2\"\n"),
            ("d2", "extends = \"d3\"\n"),
            ("d3", "extends = \"d4\"\n"),
            ("d4", "extends = \"glacier\"\n"),
        };

        var catalog = UserThemeCodec.ResolveThemeCatalog(Files(files.ToArray()));
        foreach (var entry in catalog)
        {
            foreach (var diag in entry.Diagnostics)
            {
                seen.Add(diag.Code);
                // Every diagnostic formats cleanly in both en-US and zh-CN.
                Assert.False(string.IsNullOrEmpty(UserThemeCodec.FormatDiagnostic(diag, MessageCatalog.EnUs)));
                Assert.False(string.IsNullOrEmpty(UserThemeCodec.FormatDiagnostic(diag, MessageCatalog.ZhCn)));
            }
        }

        Assert.Equal(15, ThemeDiagnosticCodeExtensions.All.Length);
        Assert.Equal(ThemeDiagnosticCodeExtensions.All.ToHashSet(), seen);

        var cycA = Find(catalog, "cyc-a");
        Assert.Equal(ThemeEntryStatus.Broken, cycA.Status);
        Assert.Equal("cyc-a → cyc-b → cyc-a", cycA.Diagnostics[0].Params["chain"]);

        var reserved = Find(catalog, "basalt", ThemeSource.User);
        Assert.Equal(ThemeEntryStatus.Broken, reserved.Status);
        Assert.Equal(ThemeDiagnosticCode.ReservedId, reserved.Diagnostics[0].Code);

        var odd = Find(catalog, "odd");
        Assert.Equal(ThemeEntryStatus.Warnings, odd.Status);
        Assert.Equal(UiThemes.BuiltinTheme("glacier")!.Seeds, odd.Definition!.Seeds);

        var murky = Find(catalog, "murky");
        Assert.Equal(ThemeEntryStatus.Warnings, murky.Status);
        Assert.All(murky.Diagnostics, static d => Assert.Equal(ThemeDiagnosticSeverity.Warning, d.Severity));
        var panelFail = murky.Diagnostics.First(d => d.Code == ThemeDiagnosticCode.LowContrast && (string)d.Params["bg"]! == "surface.panel");
        Assert.Equal("colors.\"text.primary\"", panelFail.Path);
        Assert.True((double)panelFail.Params["ratio"]! < 2.0);

        // Exactly 4 user themes extending builtin succeeds; 5 fails with extends-too-deep.
        var okChain = UserThemeCodec.ResolveThemeCatalog(Files(
            ("t0", "extends = \"t1\"\n"),
            ("t1", "extends = \"t2\"\n"),
            ("t2", "extends = \"t3\"\n"),
            ("t3", "extends = \"glacier\"\n")));
        Assert.Equal(ThemeEntryStatus.Ok, Find(okChain, "t0").Status);
        Assert.Equal(ThemeDiagnosticCode.ExtendsTooDeep, Find(catalog, "d0").Diagnostics[0].Code);
    }

    [Fact]
    public void ThemeFileTextRoundTripsSeedsAndOverrides()
    {
        var fjord = Find(UserThemeCodec.ResolveThemeCatalog(Files(("fjord", FjordToml))), "fjord");
        var text = UserThemeCodec.ThemeFileText(fjord.Definition!);
        Assert.Contains("name = \"Fjord\"", text, StringComparison.Ordinal);
        Assert.Contains("mode = \"dark\"", text, StringComparison.Ordinal);
        Assert.Contains("accent = \"oklch(0.72 0.12 200)\"", text, StringComparison.Ordinal);

        var copy = Find(UserThemeCodec.ResolveThemeCatalog(Files(("copy", text))), "copy");
        Assert.Equal(ThemeEntryStatus.Ok, copy.Status);
        Assert.Equal(fjord.Definition!.Seeds.Base, copy.Definition!.Seeds.Base);
        Assert.Equal(0.6, copy.Definition.Seeds.Contrast);
        Assert.Equal(
            ColorMath.ColorText(fjord.Definition.Seeds.Accent),
            ColorMath.ColorText(copy.Definition.Seeds.Accent));
        Assert.Equal(
            ColorMath.ColorText(fjord.Definition.Overrides[ColorTokenName.SurfacePanel]),
            ColorMath.ColorText(copy.Definition.Overrides[ColorTokenName.SurfacePanel]));
    }
}
